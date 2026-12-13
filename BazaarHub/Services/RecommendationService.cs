using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace BazaarHub.Services;

public record ScoredItem(Item Item, double Score, string Reason);

public interface IRecommendationService
{
    Task RecordAsync(string userId, int itemId, InteractionType type, CancellationToken ct = default);
    Task<List<ScoredItem>> GetRecommendationsAsync(string userId, int take = 12, CancellationToken ct = default);
}

public class RecommendationService : IRecommendationService
{
    private const double HalfLifeDays = 14;
    private const double AffinityWeight = 0.7;
    private const double PopularityWeight = 0.3;

    // Popularity is the same for every user, so it is computed once and shared.
    private const string PopularityCacheKey = "recommendations:popularity";
    private static readonly TimeSpan PopularityCacheDuration = TimeSpan.FromMinutes(5);

    private sealed record PopularitySnapshot(Dictionary<int, double> Scores, double Max);

    private static double TypeWeight(InteractionType type) => type switch
    {
        InteractionType.Purchase => 5.0,
        InteractionType.Wishlist => 3.0,
        _ => 1.0
    };

    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ICurrentUserService _currentUser;
    private readonly TimeProvider _time;
    private readonly IMemoryCache _cache;
    private readonly ILogger<RecommendationService> _logger;

    public RecommendationService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ICurrentUserService currentUser,
        TimeProvider time,
        IMemoryCache cache,
        ILogger<RecommendationService> logger)
    {
        _dbFactory = dbFactory;
        _currentUser = currentUser;
        _time = time;
        _cache = cache;
        _logger = logger;
    }

    // Aggregated in the database and cached, so it is not recomputed on every click.
    // A cancelled computation throws, so nothing partial is ever cached.
    private async Task<PopularitySnapshot> GetPopularityAsync(ApplicationDbContext db, CancellationToken ct) =>
        (await _cache.GetOrCreateAsync(PopularityCacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PopularityCacheDuration;

            var scores = await db.CustomerInterests
                .AsNoTracking()
                .GroupBy(i => i.ItemId)
                .Select(g => new
                {
                    ItemId = g.Key,
                    Score = g.Sum(i =>
                        i.Type == InteractionType.Purchase ? 5.0 :
                        i.Type == InteractionType.Wishlist ? 3.0 : 1.0)
                })
                .ToDictionaryAsync(r => r.ItemId, r => r.Score, ct);

            return new PopularitySnapshot(scores, scores.Count > 0 ? scores.Values.Max() : 0);
        }))!;

    private async Task<bool> CanAccessUserAsync(string userId) =>
        await _currentUser.GetVerifiedInRoleAsync(userId, AppRoles.Customer, AppRoles.Admin) is not null;

    public async Task RecordAsync(string userId, int itemId, InteractionType type, CancellationToken ct = default)
    {
        if (!await CanAccessUserAsync(userId))
            return;

        // Purchases are recorded only by OrderService when an order is placed.
        if (itemId <= 0 || type is not (InteractionType.View or InteractionType.Wishlist))
            return;

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var item = await db.Items
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == itemId && i.Status == ProductStatus.Active, ct);
            if (item is null)
                return;

            // Ignore repeats of the same action within 5 minutes.
            var now = _time.GetUtcNow().UtcDateTime;
            var since = now.AddMinutes(-5);
            if (await db.CustomerInterests.AnyAsync(i =>
                    i.UserId == userId && i.ItemId == itemId &&
                    i.Type == type && i.CreatedAt > since, ct))
                return;

            db.CustomerInterests.Add(new CustomerInterest
            {
                UserId = userId,
                ItemId = itemId,
                Category = CategoryRules.OrDefault(item.Category),
                Type = type,
                CreatedAt = now
            });

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException)
        {
            _logger.LogError(
                ex,
                "Failed to record interest for user {UserId}, item {ItemId}, type {Type}.",
                userId,
                itemId,
                type);
        }
    }

    public async Task<List<ScoredItem>> GetRecommendationsAsync(
        string userId, int take = 12, CancellationToken ct = default)
    {
        if (!await CanAccessUserAsync(userId))
            return new List<ScoredItem>();

        take = Math.Clamp(take, 1, ValidationLimits.MaxRecommendationsPerRequest);

        var now = _time.GetUtcNow().UtcDateTime;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var history = await db.CustomerInterests
            .AsNoTracking()
            .Where(i => i.UserId == userId)
            .OrderByDescending(i => i.CreatedAt)
            .Take(ValidationLimits.MaxRecommendationHistory)
            .Select(i => new { i.Category, i.Type, i.CreatedAt })
            .ToListAsync(ct);

        var affinity = new Dictionary<string, double>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var entry in history)
        {
            var ageDays = Math.Max(0, (now - entry.CreatedAt).TotalDays);
            var decay = Math.Pow(0.5, ageDays / HalfLifeDays);

            affinity[entry.Category] =
                affinity.GetValueOrDefault(entry.Category)
                + TypeWeight(entry.Type) * decay;
        }

        var maxAffinity = affinity.Count > 0
            ? affinity.Values.Max()
            : 0;

        var snapshot = await GetPopularityAsync(db, ct);
        var popularity = snapshot.Scores;
        var maxPop = snapshot.Max;

        var items = await db.Items
            .AsNoTracking()
            .Where(i => i.Status == ProductStatus.Active)
            .Include(i => i.Images.Where(p => p.IsPrimary))
            .Include(i => i.Variants.Where(v => v.IsActive))
            .Include(i => i.Attributes)
            .AsSplitQuery()
            .OrderByDescending(i => i.Stock > 0)
            .ThenBy(i => i.Name)
            .Take(ValidationLimits.MaxRecommendationCandidates)
            .ToListAsync(ct);
        var hasHistory = maxAffinity > 0;

        var scored = items.Select(item =>
        {
            var category = CategoryRules.OrDefault(item.Category);

            var affinityScore = hasHistory
                ? affinity.GetValueOrDefault(category) / maxAffinity
                : 0;

            var popularityScore = maxPop > 0
                ? popularity.GetValueOrDefault(item.Id) / maxPop
                : 0;

            var score = hasHistory
                ? AffinityWeight * affinityScore
                    + PopularityWeight * popularityScore
                : popularityScore;

            var reason = !hasHistory
                ? "Popular right now"
                : affinityScore > 0.5
                    ? $"Because you like {category}"
                    : popularityScore > 0.5
                        ? "Trending with other buyers"
                        : "You might also like";

            return new ScoredItem(item, score, reason);
        });

        return scored
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Item.Name)
            .Take(take)
            .ToList();
    }
}
