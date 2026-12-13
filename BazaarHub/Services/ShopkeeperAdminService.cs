using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.Data.Common;

namespace BazaarHub.Services;

public sealed class ShopkeeperOverview
{
    public List<Shop> Shops { get; init; } = new();
    public List<ApplicationUser> Shopkeepers { get; init; } = new();
    public List<ShopAssignment> Assignments { get; init; } = new();
}

public interface IShopkeeperAdminService
{
    Task<ShopkeeperOverview> GetOverviewAsync(string adminId, CancellationToken ct = default);
    Task<Result<ApplicationUser>> CreateAsync(
        string adminId, string email, string password, IReadOnlyList<int> shopIds, CancellationToken ct = default);
    Task<Result<ShopAssignment>> RemoveAssignmentAsync(
        string adminId, int assignmentId, CancellationToken ct = default);
}

/// <summary>
/// Admin-only shopkeeper account and assignment operations.
/// Pages must not touch the DbContext or UserManager for these actions.
/// Each operation gets its own DI scope, so UserManager and the DbContext share
/// one short-lived context and one transaction.
/// </summary>
public sealed class ShopkeeperAdminService(
    IServiceScopeFactory scopeFactory,
    ICurrentUserService currentUser,
    ILogger<ShopkeeperAdminService> logger) : IShopkeeperAdminService
{
    public async Task<ShopkeeperOverview> GetOverviewAsync(string adminId, CancellationToken ct = default)
    {
        if (await AdminAsync(adminId) is null)
            return new();

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var shops = await db.Shops
            .AsNoTracking()
            .OrderBy(s => s.Name)
            .ToListAsync(ct);

        var assignments = await db.ShopAssignments
            .AsNoTracking()
            .ToListAsync(ct);

        var users = await userManager.GetUsersInRoleAsync(AppRoles.Shopkeeper);

        return new ShopkeeperOverview
        {
            Shops = shops,
            Shopkeepers = users.ToList(),
            Assignments = assignments
        };
    }

    public async Task<Result<ApplicationUser>> CreateAsync(
        string adminId, string email, string password, IReadOnlyList<int> shopIds, CancellationToken ct = default)
    {
        var admin = await AdminAsync(adminId);
        if (admin is null)
            return new(false, "You are not authorized to perform this operation.");

        email = email?.Trim() ?? "";
        password ??= "";

        if (string.IsNullOrWhiteSpace(email) ||
            email.Length > ValidationLimits.MaxEmailLength ||
            !new EmailAddressAttribute().IsValid(email))
            return new(false, "Enter a valid email address.");

        if (string.IsNullOrWhiteSpace(password))
            return new(false, "Password is required.");

        if (password.Length < ValidationLimits.MinPasswordLength)
            return new(false, $"Password must be at least {ValidationLimits.MinPasswordLength} characters.");

        if (shopIds is null || shopIds.Count == 0)
            return new(false, "Please select at least one shop to assign.");

        var distinctIds = shopIds.Where(id => id > 0).Distinct().ToList();
        if (distinctIds.Count == 0)
            return new(false, "One or more selected shop IDs are invalid.");

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var validShopIds = await db.Shops
            .AsNoTracking()
            .Where(s => distinctIds.Contains(s.Id))
            .Select(s => s.Id)
            .ToListAsync(ct);

        if (validShopIds.Count != distinctIds.Count)
            return new(false, "One or more selected shops do not exist.");

        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var createResult = await userManager.CreateAsync(user, password);
            if (!createResult.Succeeded)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return new(false, string.Join(" ", createResult.Errors.Select(e => e.Description)));
            }

            var roleResult = await userManager.AddToRoleAsync(user, AppRoles.Shopkeeper);
            if (!roleResult.Succeeded)
            {
                await tx.RollbackAsync(CancellationToken.None);
                logger.LogError("Shopkeeper role assignment failed for a newly created account.");
                return new(false, "The shopkeeper account could not be assigned its required role.");
            }

            foreach (var shopId in validShopIds)
            {
                db.ShopAssignments.Add(new ShopAssignment
                {
                    ShopkeeperId = user.Id,
                    ShopId = shopId
                });
            }

            await db.SaveChangesAsync(ct);

            // Not cancellable: account, role and assignments must commit together or not at all.
            await tx.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            // Disposing the uncommitted transaction rolls it back.
            logger.LogError(ex, "Admin {AdminId} failed to create a shopkeeper account.", admin.Id);
            return new(false, "Unable to create the shopkeeper account. Please try again.");
        }

        logger.LogInformation(
            "Admin {AdminId} created shopkeeper {ShopkeeperId} with {ShopCount} shop assignment(s).",
            admin.Id, user.Id, validShopIds.Count);

        return new(true, $"Shopkeeper '{email}' created and assigned to {validShopIds.Count} shop(s).", user);
    }

    public async Task<Result<ShopAssignment>> RemoveAssignmentAsync(
        string adminId, int assignmentId, CancellationToken ct = default)
    {
        var admin = await AdminAsync(adminId);
        if (admin is null)
            return new(false, "You are not authorized to perform this operation.");

        if (assignmentId <= 0)
            return new(false, "Invalid shop assignment.");

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var existing = await db.ShopAssignments
            .FirstOrDefaultAsync(a => a.Id == assignmentId, ct);

        if (existing is null)
            return new(false, "The selected assignment no longer exists.");

        try
        {
            db.ShopAssignments.Remove(existing);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            logger.LogError(ex, "Admin {AdminId} failed to remove assignment {AssignmentId}.", admin.Id, assignmentId);
            return new(false, "Unable to remove the shop assignment. Please try again.");
        }

        logger.LogInformation(
            "Admin {AdminId} removed assignment of shopkeeper {ShopkeeperId} from shop {ShopId}.",
            admin.Id, existing.ShopkeeperId, existing.ShopId);

        return new(true, "Shop assignment removed successfully.", existing);
    }

    private Task<ApplicationUser?> AdminAsync(string userId) =>
        currentUser.GetVerifiedInRoleAsync(userId, AppRoles.Admin);
}
