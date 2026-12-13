using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace BazaarHub.Services;

/// <summary>One page of sales. The counts and totals cover every sale, not only this page.</summary>
public sealed record SalesPage(List<Sale> Items, int Total, int Page, long ItemsSold, decimal Revenue)
{
    public static SalesPage Empty { get; } = new(new(), 0, 1, 0, 0);
}

public interface ISaleService
{
    /// <summary>Records a counter sale for the signed-in shopkeeper.</summary>
    Task<Result<Sale>> RecordAsync(
        int shopId, int itemId, int? variantId, int quantity, CancellationToken ct = default);

    /// <summary>Shops the signed-in shopkeeper is assigned to.</summary>
    Task<List<Shop>> GetMyShopsAsync(CancellationToken ct = default);

    /// <summary>Sellable (active) items of an assigned shop. Empty if the caller is not assigned.</summary>
    Task<List<Item>> GetShopItemsAsync(int shopId, CancellationToken ct = default);

    /// <summary>Active variants of an item in an assigned shop.</summary>
    Task<List<ProductVariant>> GetActiveVariantsAsync(int shopId, int itemId, CancellationToken ct = default);

    /// <summary>The signed-in shopkeeper's sales, newest first. Null if loading failed.</summary>
    Task<SalesPage?> GetHistoryAsync(int page, int pageSize, CancellationToken ct = default);
}

public sealed class SaleService(
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICurrentUserService currentUser,
    IShopAccessService shopAccess,
    IInventoryService inventory,
    TimeProvider time,
    ILogger<SaleService> logger) : ISaleService
{
    public async Task<Result<Sale>> RecordAsync(
        int shopId, int itemId, int? variantId, int quantity, CancellationToken ct = default)
    {
        try
        {
            return await RecordCoreAsync(shopId, itemId, variantId, quantity, ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            logger.LogError(ex, "Sale failed for shop {ShopId}, item {ItemId}.", shopId, itemId);
            return new(false, "The sale could not be recorded. Please try again.");
        }
    }

    private Task<ApplicationUser?> GetShopkeeperAsync() =>
        currentUser.GetCurrentInRoleAsync(AppRoles.Shopkeeper);

    public async Task<List<Shop>> GetMyShopsAsync(CancellationToken ct = default)
    {
        var user = await GetShopkeeperAsync();
        if (user is null)
            return new();

        var shopIds = await shopAccess.GetAssignedShopIdsAsync(user.Id, ct);
        if (shopIds.Count == 0)
            return new();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Shops
            .AsNoTracking()
            .Where(s => shopIds.Contains(s.Id))
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
    }

    public async Task<List<Item>> GetShopItemsAsync(int shopId, CancellationToken ct = default)
    {
        var user = await GetShopkeeperAsync();
        if (user is null || !await shopAccess.IsShopkeeperAssignedAsync(user.Id, shopId, ct))
            return new();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Items
            .AsNoTracking()
            .Where(i => i.ShopId == shopId && i.Status == ProductStatus.Active)
            .OrderBy(i => i.Name)
            .ToListAsync(ct);
    }

    public async Task<List<ProductVariant>> GetActiveVariantsAsync(
        int shopId, int itemId, CancellationToken ct = default)
    {
        var user = await GetShopkeeperAsync();
        if (user is null || !await shopAccess.IsShopkeeperAssignedAsync(user.Id, shopId, ct))
            return new();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        return await db.ProductVariants
            .AsNoTracking()
            .Where(v => v.ItemId == itemId && v.Item.ShopId == shopId && v.IsActive)
            .OrderBy(v => v.SKU)
            .ToListAsync(ct);
    }

    public async Task<SalesPage?> GetHistoryAsync(int page, int pageSize, CancellationToken ct = default)
    {
        var user = await GetShopkeeperAsync();
        if (user is null)
            return SalesPage.Empty;

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);

            var query = db.Sales
                .AsNoTracking()
                .Where(s => s.ShopkeeperId == user.Id);

            var total = await query.CountAsync(ct);
            var itemsSold = await query.SumAsync(s => (long)s.QuantitySold, ct);
            var revenue = await query.SumAsync(s => s.TotalPrice, ct);

            pageSize = Math.Clamp(pageSize, 1, ValidationLimits.MaxPageSize);
            var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
            page = Math.Clamp(page, 1, lastPage);

            var sales = await query
                .Include(s => s.Shop)
                .Include(s => s.Item)
                .OrderByDescending(s => s.SaleDate)
                .ThenByDescending(s => s.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return new(sales, total, page, itemsSold, revenue);
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "Failed to load sales history for shopkeeper {UserId}.", user.Id);
            return null;
        }
    }

    private async Task<Result<Sale>> RecordCoreAsync(
        int shopId, int itemId, int? variantId, int quantity, CancellationToken ct)
    {
        var user = await GetShopkeeperAsync();
        if (user is null)
            return new(false, "You are not authorized to make sales.");

        if (shopId <= 0 || !await shopAccess.IsShopkeeperAssignedAsync(user.Id, shopId, ct))
            return new(false, "You are not assigned to the selected shop.");

        if (itemId <= 0)
            return new(false, "Please select an item.");

        if (quantity < 1)
            return new(false, "Enter a valid quantity.");

        if (quantity > ValidationLimits.MaxQuantityPerTransaction)
            return new(false, $"Quantity cannot exceed {ValidationLimits.MaxQuantityPerTransaction:N0} units.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var item = await db.Items
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId && i.ShopId == shopId, ct);

        if (item is null)
            return new(false, "The selected item does not belong to this shop.");

        // Same rule as customer orders: only approved, live products can be sold.
        if (item.Status != ProductStatus.Active)
            return new(false, "That product is not available for sale.");

        ProductVariant? variant = null;
        if (await db.ProductVariants.AnyAsync(v => v.ItemId == itemId && v.IsActive, ct))
        {
            if (variantId is null or <= 0)
                return new(false, "Please select an option.");

            variant = await db.ProductVariants
                .AsNoTracking()
                .FirstOrDefaultAsync(v => v.Id == variantId && v.ItemId == itemId && v.IsActive, ct);

            if (variant is null)
                return new(false, "That option is not available.");
        }

        var unitPrice = variant?.Price ?? item.Price;

        var priceCheck = CommerceRules.ValidatePrice(unitPrice, quantity, out var totalPrice);
        if (priceCheck == PriceCheck.InvalidPrice)
            return new(false, "This item has an invalid price and cannot be sold.");
        if (priceCheck == PriceCheck.TotalOverflow)
            return new(false, "The sale total is too large.");

        // requireActiveProduct also covers a product archived after the check above.
        if (!await inventory.TryTakeAsync(
                db, item.Id, item.ShopId, variant?.Id, quantity, requireActiveProduct: true, ct: ct))
        {
            var left = await inventory.GetStockAsync(db, item.Id, item.ShopId, variant?.Id, ct);

            return new(false, left is null
                ? "The selected item no longer exists."
                : $"Not enough stock. Only {left.Value} available.");
        }

        var label = variant is null ? null : CommerceRules.VariantLabel(variant);

        var sale = new Sale
        {
            ItemId = item.Id,
            VariantId = variant?.Id,
            VariantLabel = label,
            QuantitySold = quantity,
            TotalPrice = totalPrice,
            SaleDate = time.GetUtcNow().UtcDateTime,
            ShopkeeperId = user.Id,
            ShopId = item.ShopId
        };

        db.Sales.Add(sale);
        await db.SaveChangesAsync(ct);

        // Not cancellable: once the commit starts, its outcome must not depend on the caller leaving.
        await tx.CommitAsync(CancellationToken.None);

        logger.LogInformation(
            "Shopkeeper {ShopkeeperId} recorded sale {SaleId}: item {ItemId} variant {VariantId} x {Quantity}, shop {ShopId}.",
            user.Id, sale.Id, item.Id, variant?.Id, quantity, item.ShopId);

        return new(true,
            $"Sale recorded: {quantity} x {item.Name}{(label is null ? "" : $" ({label})")} = Rs. {sale.TotalPrice:N2}",
            sale);
    }
}
