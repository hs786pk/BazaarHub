using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Services;

public interface IShopAccessService
{
    Task<bool> IsShopkeeperAssignedAsync(string shopkeeperId, int shopId, CancellationToken ct = default);
    Task<List<int>> GetAssignedShopIdsAsync(string shopkeeperId, CancellationToken ct = default);
    Task<List<Shop>> GetAssignedShopsAsync(string shopkeeperId, CancellationToken ct = default);
}

/// <summary>
/// Central place for shop-assignment checks so pages and services
/// cannot drift on cross-shop access rules.
/// </summary>
public sealed class ShopAccessService : IShopAccessService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;

    public ShopAccessService(IDbContextFactory<ApplicationDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<bool> IsShopkeeperAssignedAsync(string shopkeeperId, int shopId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(shopkeeperId) || shopId <= 0)
            return false;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.ShopAssignments
            .AsNoTracking()
            .AnyAsync(a => a.ShopkeeperId == shopkeeperId && a.ShopId == shopId, ct);
    }

    public async Task<List<int>> GetAssignedShopIdsAsync(string shopkeeperId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(shopkeeperId))
            return new List<int>();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.ShopAssignments
            .AsNoTracking()
            .Where(a => a.ShopkeeperId == shopkeeperId)
            .Select(a => a.ShopId)
            .ToListAsync(ct);
    }

    public async Task<List<Shop>> GetAssignedShopsAsync(string shopkeeperId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(shopkeeperId))
            return new();

        var ids = await GetAssignedShopIdsAsync(shopkeeperId, ct);
        if (ids.Count == 0)
            return new();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Shops
            .AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
    }
}
