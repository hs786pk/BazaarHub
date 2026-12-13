using BazaarHub.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;

namespace BazaarHub.Services;

/// <summary>
/// Single place that turns the server-side principal into a user and checks roles.
/// A user id passed in by a page is only ever compared with the signed-in user, never trusted.
/// Identity lookups run in their own DI scope, so they never share the circuit's DbContext.
/// </summary>
public interface ICurrentUserService
{
    /// <summary>The signed-in user, or null.</summary>
    Task<ApplicationUser?> GetCurrentAsync();

    /// <summary>The signed-in user, only if <paramref name="claimedUserId"/> is theirs.</summary>
    Task<ApplicationUser?> GetVerifiedAsync(string? claimedUserId);

    /// <summary>The signed-in user, only if they hold at least one of the roles.</summary>
    Task<ApplicationUser?> GetCurrentInRoleAsync(params string[] roles);

    /// <summary>Verified user (see <see cref="GetVerifiedAsync"/>) who also holds one of the roles.</summary>
    Task<ApplicationUser?> GetVerifiedInRoleAsync(string? claimedUserId, params string[] roles);

    Task<bool> IsInRoleAsync(ApplicationUser user, string role);
}

public sealed class CurrentUserService(
    AuthenticationStateProvider authProvider,
    IServiceScopeFactory scopeFactory,
    ILogger<CurrentUserService> logger) : ICurrentUserService
{
    public async Task<ApplicationUser?> GetCurrentAsync()
    {
        var state = await authProvider.GetAuthenticationStateAsync();

        if (state.User.Identity?.IsAuthenticated != true)
            return null;

        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        return await userManager.GetUserAsync(state.User);
    }

    public async Task<ApplicationUser?> GetVerifiedAsync(string? claimedUserId)
    {
        var user = await GetCurrentAsync();
        if (user is null)
            return null;

        if (user.Id != claimedUserId)
        {
            logger.LogWarning("Access denied: caller {CallerId} acted as {RequestedId}.", user.Id, claimedUserId);
            return null;
        }

        return user;
    }

    public async Task<ApplicationUser?> GetCurrentInRoleAsync(params string[] roles) =>
        await RequireRoleAsync(await GetCurrentAsync(), roles);

    public async Task<ApplicationUser?> GetVerifiedInRoleAsync(string? claimedUserId, params string[] roles) =>
        await RequireRoleAsync(await GetVerifiedAsync(claimedUserId), roles);

    public async Task<bool> IsInRoleAsync(ApplicationUser user, string role)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        return await userManager.IsInRoleAsync(user, role);
    }

    private async Task<ApplicationUser?> RequireRoleAsync(ApplicationUser? user, string[] roles)
    {
        if (user is null)
            return null;

        foreach (var role in roles)
            if (await IsInRoleAsync(user, role))
                return user;

        logger.LogWarning("Access denied: user {UserId} lacks any of the roles {Roles}.", user.Id, string.Join('/', roles));
        return null;
    }
}
