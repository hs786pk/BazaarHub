using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Services;

public sealed record ShopResult(bool Ok, string Message, Shop? Shop = null);

public interface IShopService
{
    Task<List<Shop>> GetAllAsync(string adminId);
    Task<ShopResult> CreateAsync(string adminId, string name, string location);
    Task<ShopResult> DeleteAsync(string adminId, int shopId);
}

/// <summary>
/// Admin-only shop catalogue operations. Pages must not touch the DbContext
/// for these actions.
/// </summary>
public sealed class ShopService(
    IDbContextFactory<ApplicationDbContext> dbFactory,
    ICurrentUserService currentUser,
    ILogger<ShopService> logger) : IShopService
{
    public async Task<List<Shop>> GetAllAsync(string adminId)
    {
        if (await AdminAsync(adminId) is null)
            return new();

        await using var db = await dbFactory.CreateDbContextAsync();

        return await db.Shops
            .AsNoTracking()
            .OrderBy(s => s.Name)
            .ToListAsync();
    }

    public async Task<ShopResult> CreateAsync(string adminId, string name, string location)
    {
        var admin = await AdminAsync(adminId);
        if (admin is null)
            return new(false, "You are not authorized to add shops.");

        name = name?.Trim() ?? "";
        location = location?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(name))
            return new(false, "Shop name is required.");

        if (name.Length > ValidationLimits.ShopNameMaxLength)
            return new(false, $"Shop name cannot exceed {ValidationLimits.ShopNameMaxLength} characters.");

        if (location.Length > ValidationLimits.ShopLocationMaxLength)
            return new(false, $"Location cannot exceed {ValidationLimits.ShopLocationMaxLength} characters.");

        await using var db = await dbFactory.CreateDbContextAsync();

        if (await db.Shops.AnyAsync(s => s.Name == name && s.Location == location))
            return new(false, "A shop with this name and location already exists.");

        var shop = new Shop { Name = name, Location = location };
        db.Shops.Add(shop);

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Admin {AdminId} failed to create a shop.", admin.Id);
            return new(false, "Unable to add the shop. Please try again.");
        }

        logger.LogInformation("Admin {AdminId} created shop {ShopId}.", admin.Id, shop.Id);
        return new(true, "Shop added.", shop);
    }

    public async Task<ShopResult> DeleteAsync(string adminId, int shopId)
    {
        var admin = await AdminAsync(adminId);
        if (admin is null)
            return new(false, "You are not authorized to delete shops.");

        if (shopId <= 0)
            return new(false, "Invalid shop selection.");

        await using var db = await dbFactory.CreateDbContextAsync();

        var existing = await db.Shops.FirstOrDefaultAsync(s => s.Id == shopId);
        if (existing is null)
            return new(false, "The selected shop no longer exists.");

        var hasDependencies =
            await db.Items.AnyAsync(i => i.ShopId == existing.Id) ||
            await db.ShopAssignments.AnyAsync(a => a.ShopId == existing.Id) ||
            await db.Orders.AnyAsync(o => o.ShopId == existing.Id) ||
            await db.Sales.AnyAsync(s => s.ShopId == existing.Id);

        if (hasDependencies)
            return new(false,
                $"Cannot delete '{existing.Name}': it still has items, assignments, orders, or sales history.");

        try
        {
            db.Shops.Remove(existing);
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Admin {AdminId} failed to delete shop {ShopId}.", admin.Id, existing.Id);
            return new(false, $"Unable to delete '{existing.Name}'. Please try again.");
        }

        logger.LogInformation("Admin {AdminId} deleted shop {ShopId}.", admin.Id, existing.Id);
        return new(true, "Shop deleted.");
    }

    private Task<ApplicationUser?> AdminAsync(string userId) =>
        currentUser.GetVerifiedInRoleAsync(userId, AppRoles.Admin);
}
