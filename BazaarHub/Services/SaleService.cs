using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace BazaarHub.Services;

public sealed record SaleResult(bool Ok, string Message, Sale? Sale = null);

public interface ISaleService
{
    /// <summary>Records a counter sale for the signed-in shopkeeper.</summary>
    Task<SaleResult> RecordAsync(int shopId, int itemId, int? variantId, int quantity);

    /// <summary>Shops the signed-in shopkeeper is assigned to.</summary>
    Task<List<Shop>> GetMyShopsAsync();

    /// <summary>Items of an assigned shop. Empty if the caller is not assigned.</summary>
    Task<List<Item>> GetShopItemsAsync(int shopId);

    /// <summary>Active variants of an item in an assigned shop.</summary>
    Task<List<ProductVariant>> GetActiveVariantsAsync(int shopId, int itemId);

    /// <summary>The signed-in shopkeeper's most recent sales.</summary>
    Task<List<Sale>> GetHistoryAsync();
}

public sealed class SaleService(
    ApplicationDbContext db,
    AuthenticationStateProvider authProvider,
    UserManager<ApplicationUser> userManager,
    IShopAccessService shopAccess,
    IInventoryService inventory,
    ILogger<SaleService> logger) : ISaleService
{
    public async Task<SaleResult> RecordAsync(int shopId, int itemId, int? variantId, int quantity)
    {
        try
        {
            return await RecordCoreAsync(shopId, itemId, variantId, quantity);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            db.ChangeTracker.Clear();
            logger.LogError(ex, "Sale failed for shop {ShopId}, item {ItemId}.", shopId, itemId);
            return new(false, "The sale could not be recorded. Please try again.");
        }
    }

    // Identity always comes from the server-side principal, never from the page.
    private async Task<ApplicationUser?> GetShopkeeperAsync()
    {
        var authState = await authProvider.GetAuthenticationStateAsync();
        var user = authState.User.Identity?.IsAuthenticated == true
            ? await userManager.GetUserAsync(authState.User)
            : null;

        if (user is not null && await userManager.IsInRoleAsync(user, AppRoles.Shopkeeper))
            return user;

        logger.LogWarning("Shopkeeper access denied for user {UserId}.", user?.Id ?? "anonymous");
        return null;
    }

    public async Task<List<Shop>> GetMyShopsAsync()
    {
        var user = await GetShopkeeperAsync();
        if (user is null)
            return new();

        var shopIds = await shopAccess.GetAssignedShopIdsAsync(user.Id);

        return shopIds.Count == 0
            ? new()
            : await db.Shops
                .AsNoTracking()
                .Where(s => shopIds.Contains(s.Id))
                .OrderBy(s => s.Name)
                .ToListAsync();
    }

    public async Task<List<Item>> GetShopItemsAsync(int shopId)
    {
        var user = await GetShopkeeperAsync();
        if (user is null || !await shopAccess.IsShopkeeperAssignedAsync(user.Id, shopId))
            return new();

        return await db.Items
            .AsNoTracking()
            .Where(i => i.ShopId == shopId)
            .OrderBy(i => i.Name)
            .ToListAsync();
    }

    public async Task<List<ProductVariant>> GetActiveVariantsAsync(int shopId, int itemId)
    {
        var user = await GetShopkeeperAsync();
        if (user is null || !await shopAccess.IsShopkeeperAssignedAsync(user.Id, shopId))
            return new();

        // The item must belong to the shop the caller is assigned to.
        return await db.ProductVariants
            .AsNoTracking()
            .Where(v => v.ItemId == itemId && v.Item.ShopId == shopId && v.IsActive)
            .OrderBy(v => v.SKU)
            .ToListAsync();
    }

    public async Task<List<Sale>> GetHistoryAsync()
    {
        var user = await GetShopkeeperAsync();
        if (user is null)
            return new();

        // Recent window only, so history growth cannot pull an unbounded result set.
        const int maxSales = 500;

        try
        {
            return await db.Sales
                .AsNoTracking()
                .Where(s => s.ShopkeeperId == user.Id)
                .Include(s => s.Shop)
                .Include(s => s.Item)
                .OrderByDescending(s => s.SaleDate)
                .Take(maxSales)
                .ToListAsync();
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "Failed to load sales history for shopkeeper {UserId}.", user.Id);
            return new();
        }
    }

    private async Task<SaleResult> RecordCoreAsync(int shopId, int itemId, int? variantId, int quantity)
    {
        var user = await GetShopkeeperAsync();
        if (user is null)
            return new(false, "You are not authorized to make sales.");

        if (shopId <= 0 || !await shopAccess.IsShopkeeperAssignedAsync(user.Id, shopId))
            return new(false, "You are not assigned to the selected shop.");

        if (itemId <= 0)
            return new(false, "Please select an item.");

        if (quantity < 1)
            return new(false, "Enter a valid quantity.");

        if (quantity > ValidationLimits.MaxQuantityPerTransaction)
            return new(false, $"Quantity cannot exceed {ValidationLimits.MaxQuantityPerTransaction:N0} units.");

        await using var tx = await db.Database.BeginTransactionAsync();

        var item = await db.Items
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId && i.ShopId == shopId);

        if (item is null)
            return new(false, "The selected item does not belong to this shop.");

        // Products with active variants cannot be sold without choosing one.
        ProductVariant? variant = null;
        if (await db.ProductVariants.AnyAsync(v => v.ItemId == itemId && v.IsActive))
        {
            if (variantId is null or <= 0)
                return new(false, "Please select an option.");

            variant = await db.ProductVariants
                .AsNoTracking()
                .FirstOrDefaultAsync(v => v.Id == variantId && v.ItemId == itemId && v.IsActive);

            if (variant is null)
                return new(false, "That option is not available.");
        }

        var unitPrice = variant?.Price ?? item.Price;

        var priceCheck = CommerceRules.ValidatePrice(unitPrice, quantity, out var totalPrice);
        if (priceCheck == PriceCheck.InvalidPrice)
            return new(false, "This item has an invalid price and cannot be sold.");
        if (priceCheck == PriceCheck.TotalOverflow)
            return new(false, "The sale total is too large.");

        if (!await inventory.TryTakeAsync(item.Id, item.ShopId, variant?.Id, quantity))
        {
            var left = await inventory.GetStockAsync(item.Id, item.ShopId, variant?.Id);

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
            SaleDate = DateTime.UtcNow,
            ShopkeeperId = user.Id,
            ShopId = item.ShopId
        };

        db.Sales.Add(sale);
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        logger.LogInformation(
            "Shopkeeper {ShopkeeperId} recorded sale {SaleId}: item {ItemId} variant {VariantId} x {Quantity}, shop {ShopId}.",
            user.Id, sale.Id, item.Id, variant?.Id, quantity, item.ShopId);

        return new(true,
            $"Sale recorded: {quantity} x {item.Name}{(label is null ? "" : $" ({label})")} = Rs. {sale.TotalPrice:N2}",
            sale);
    }
}
