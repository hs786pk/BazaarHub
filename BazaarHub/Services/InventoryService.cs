using BazaarHub.Models;
using BazaarHub.Data;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Services;

/// <summary>
/// Atomic stock changes shared by orders and sales. The caller passes its
/// DbContext, so every call joins the caller's open transaction.
/// </summary>
public interface IInventoryService
{
    /// <summary>Deducts stock only if enough remains. Returns false otherwise.</summary>
    Task<bool> TryTakeAsync(
        ApplicationDbContext db, int itemId, int shopId, int? variantId, int quantity,
        bool requireActiveProduct = false, CancellationToken ct = default);

    /// <summary>Adds stock back, guarding against int overflow.</summary>
    Task<bool> RestoreAsync(
        ApplicationDbContext db, int itemId, int shopId, int? variantId, int quantity,
        CancellationToken ct = default);

    /// <summary>Current stock, or null if the item/variant no longer exists.</summary>
    Task<int?> GetStockAsync(
        ApplicationDbContext db, int itemId, int shopId, int? variantId,
        CancellationToken ct = default);
}

public sealed class InventoryService : IInventoryService
{
    public async Task<bool> TryTakeAsync(
        ApplicationDbContext db, int itemId, int shopId, int? variantId, int quantity,
        bool requireActiveProduct = false, CancellationToken ct = default)
    {
        var rows = variantId is { } vid
            ? await db.ProductVariants
                .Where(v =>
                    v.Id == vid &&
                    v.ItemId == itemId &&
                    v.IsActive &&
                    v.Stock >= quantity &&
                    (!requireActiveProduct || v.Item.Status == ProductStatus.Active))
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Stock, v => v.Stock - quantity), ct)
            : await db.Items
                .Where(i =>
                    i.Id == itemId &&
                    i.ShopId == shopId &&
                    i.Stock >= quantity &&
                    (!requireActiveProduct || i.Status == ProductStatus.Active))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Stock, i => i.Stock - quantity), ct);

        return rows > 0;
    }

    public async Task<bool> RestoreAsync(
        ApplicationDbContext db, int itemId, int shopId, int? variantId, int quantity,
        CancellationToken ct = default)
    {
        var rows = variantId is { } vid
            ? await db.ProductVariants
                .Where(v =>
                    v.Id == vid &&
                    v.ItemId == itemId &&
                    v.Stock <= int.MaxValue - quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Stock, v => v.Stock + quantity), ct)
            : await db.Items
                .Where(i =>
                    i.Id == itemId &&
                    i.ShopId == shopId &&
                    i.Stock <= int.MaxValue - quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Stock, i => i.Stock + quantity), ct);

        return rows > 0;
    }

    public Task<int?> GetStockAsync(
        ApplicationDbContext db, int itemId, int shopId, int? variantId,
        CancellationToken ct = default) =>
        variantId is { } vid
            ? db.ProductVariants.AsNoTracking()
                .Where(v => v.Id == vid && v.ItemId == itemId)
                .Select(v => (int?)v.Stock)
                .FirstOrDefaultAsync(ct)
            : db.Items.AsNoTracking()
                .Where(i => i.Id == itemId && i.ShopId == shopId)
                .Select(i => (int?)i.Stock)
                .FirstOrDefaultAsync(ct);
}
