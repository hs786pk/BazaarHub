using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Services;

public interface IShopService
{
    Task<List<Shop>> GetAllAsync(string adminId, CancellationToken ct = default);
    Task<Result<Shop>> CreateAsync(string adminId, string name, string location, CancellationToken ct = default);
    Task<Result<Shop>> DeleteAsync(string adminId, int shopId, CancellationToken ct = default);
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
    public async Task<List<Shop>> GetAllAsync(string adminId, CancellationToken ct = default)
    {
        if (await AdminAsync(adminId) is null)
            return new();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        return await db.Shops
            .AsNoTracking()
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
    }

    public async Task<Result<Shop>> CreateAsync(
        string adminId, string name, string location, CancellationToken ct = default)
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

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        if (await db.Shops.AnyAsync(s => s.Name == name && s.Location == location, ct))
            return new(false, "A shop with this name and location already exists.");

        var shop = new Shop { Name = name, Location = location };
        db.Shops.Add(shop);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Admin {AdminId} failed to create a shop.", admin.Id);
            return new(false, "Unable to add the shop. Please try again.");
        }

        logger.LogInformation("Admin {AdminId} created shop {ShopId}.", admin.Id, shop.Id);
        return new(true, "Shop added.", shop);
    }

    public async Task<Result<Shop>> DeleteAsync(string adminId, int shopId, CancellationToken ct = default)
    {
        var admin = await AdminAsync(adminId);
        if (admin is null)
            return new(false, "You are not authorized to delete shops.");

        if (shopId <= 0)
            return new(false, "Invalid shop selection.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var existing = await db.Shops.FirstOrDefaultAsync(s => s.Id == shopId, ct);
        if (existing is null)
            return new(false, "The selected shop no longer exists.");

        var hasDependencies =
            await db.Items.AnyAsync(i => i.ShopId == existing.Id, ct) ||
            await db.ShopAssignments.AnyAsync(a => a.ShopId == existing.Id, ct) ||
            await db.Orders.AnyAsync(o => o.ShopId == existing.Id, ct) ||
            await db.Sales.AnyAsync(s => s.ShopId == existing.Id, ct);

        if (hasDependencies)
            return new(false,
                $"Cannot delete '{existing.Name}': it still has items, assignments, orders, or sales history.");

        try
        {
            db.Shops.Remove(existing);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Admin {AdminId} failed to delete shop {ShopId}.", admin.Id, existing.Id);
            return new(false, $"Unable to delete '{existing.Name}'. Please try again.");
        }

        logger.LogInformation("Admin {AdminId} deleted shop {ShopId}.", admin.Id, existing.Id);
        return new(true, "Shop deleted.", existing);
    }

    private Task<ApplicationUser?> AdminAsync(string userId) =>
        currentUser.GetVerifiedInRoleAsync(userId, AppRoles.Admin);
}
