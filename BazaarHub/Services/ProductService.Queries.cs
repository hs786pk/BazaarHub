using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Services;

// Read side: storefront, shop, editor and approval lists.
public sealed partial class ProductService
{
    // ---- Queries ---------------------------------------------------------
    // Customer storefront: approved, active products only. Filtering and paging
    // run in the database, so only one page of rows is ever loaded.
    public async Task<CatalogPage> GetCatalogPageAsync(
        string userId, string? search, string? category, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await CanBrowseCatalogAsync(userId))
            return new(new(), 0, 1);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = CatalogQuery(db, search, category);
        var total = await query.CountAsync(ct);

        pageSize = Math.Clamp(pageSize, 1, ValidationLimits.MaxPageSize);
        var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Clamp(page, 1, lastPage);

        var items = await query
            .Include(i => i.Images.Where(p => p.IsPrimary))
            .Include(i => i.Variants.Where(v => v.IsActive))
            .Include(i => i.Attributes)
            .AsSplitQuery()
            .OrderBy(i => i.Name)
            .ThenBy(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new(items, total, page);
    }

    public async Task<List<string>> GetCatalogCategoriesAsync(string userId, CancellationToken ct = default)
    {
        if (!await CanBrowseCatalogAsync(userId))
            return new();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var raw = await db.Items
            .AsNoTracking()
            .Where(i => i.Status == ProductStatus.Active)
            .Select(i => i.Category)
            .Distinct()
            .ToListAsync(ct);

        return raw
            .Select(CategoryRules.OrDefault)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c)
            .ToList();
    }

    public async Task<List<string>> GetCategorySuggestionsAsync(string adminId, CancellationToken ct = default)
    {
        if (await AdminAsync(adminId) is null)
            return new();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var raw = await db.Items
            .AsNoTracking()
            .Where(i => i.Category != null && i.Category != "")
            .Select(i => i.Category!)
            .Distinct()
            .ToListAsync(ct);

        return raw
            .Select(c => CategoryRules.Normalize(c))
            .Where(c => c is not null)
            .Select(c => c!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c)
            .ToList();
    }

    private async Task<bool> CanBrowseCatalogAsync(string userId)
    {
        return await _currentUser.GetVerifiedInRoleAsync(userId, AppRoles.Customer, AppRoles.Admin) is not null;
    }

    private IQueryable<Item> CatalogQuery(
        ApplicationDbContext db, string? search, string? category)
    {
        var query = db.Items
            .AsNoTracking()
            .Where(i => i.Status == ProductStatus.Active);

        var term = search?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            if (term.Length > ValidationLimits.ItemNameMaxLength)
                term = term[..ValidationLimits.ItemNameMaxLength];

            query = query.Where(i => i.Name.Contains(term));
        }

        var cat = CategoryRules.Normalize(category);
        if (CategoryRules.IsDefault(cat))
            query = query.Where(i => i.Category == null || i.Category == "" || i.Category == CategoryRules.Default);
        else if (cat is not null)
            query = query.Where(i => i.Category == cat);

        return query;
    }

    public async Task<CatalogPage> GetMyProductsAsync(
        string userId, int page, int pageSize, CancellationToken ct = default)
    {
        var user = await _currentUser.GetVerifiedInRoleAsync(userId, AppRoles.Shopkeeper);
        if (user is null)
            return new(new(), 0, 1);

        var shopIds = await _shopAccess.GetAssignedShopIdsAsync(user.Id, ct);
        if (shopIds.Count == 0)
            return new(new(), 0, 1);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var query = db.Items
            .AsNoTracking()
            .Where(i => shopIds.Contains(i.ShopId));
        var total = await query.CountAsync(ct);

        pageSize = Math.Clamp(pageSize, 1, ValidationLimits.MaxPageSize);
        var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Clamp(page, 1, lastPage);

        var items = await query
            .Include(i => i.Shop)
            .Include(i => i.Images.Where(p => p.IsPrimary))
            .OrderByDescending(i => i.UpdatedAt)
            .ThenByDescending(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new(items, total, page);
    }

    // Administrator view of one shop's catalogue (all statuses).
    public async Task<List<Item>> GetShopProductsAsync(string adminId, int shopId, CancellationToken ct = default)
    {
        if (shopId <= 0 || await AdminAsync(adminId) is null)
            return new();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Items
            .AsNoTracking()
            .Where(i => i.ShopId == shopId)
            .OrderBy(i => i.Name)
            .Take(ValidationLimits.MaxShopProducts)
            .ToListAsync(ct);
    }

    public async Task<Item?> GetForEditAsync(string userId, int itemId, CancellationToken ct = default)
    {
        var user = await _currentUser.GetVerifiedAsync(userId);
        if (user is null)
            return null;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // Untracked copy: edits in the UI are never saved by accident.
        var item = await db.Items
            .AsNoTracking()
            .Include(i => i.Attributes)
            .Include(i => i.Variants)
            .Include(i => i.Images)
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        return item is not null && await CanManageAsync(user, item.ShopId, ct) ? item : null;
    }

    public async Task<CatalogPage> GetPendingApprovalAsync(
        string adminId, int page, int pageSize, CancellationToken ct = default)
    {
        if (await AdminAsync(adminId) is null)
            return new(new(), 0, 1);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var query = db.Items
            .AsNoTracking()
            .Where(i => i.Status == ProductStatus.PendingApproval);
        var total = await query.CountAsync(ct);

        pageSize = Math.Clamp(pageSize, 1, ValidationLimits.MaxPageSize);
        var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Clamp(page, 1, lastPage);

        var items = await query
            .Include(i => i.Shop)
            .Include(i => i.Images.Where(p => p.IsPrimary))
            .OrderBy(i => i.UpdatedAt)
            .ThenBy(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new(items, total, page);
    }
}
