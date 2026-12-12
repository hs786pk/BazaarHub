using BazaarHub.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;

namespace BazaarHub.Services;

/// <summary>
/// Single place that turns the server-side principal into a user and checks roles.
/// A user id passed in by a page is only ever compared with the signed-in user, never trusted.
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
    UserManager<ApplicationUser> userManager,
    ILogger<CurrentUserService> logger) : ICurrentUserService
{
    public async Task<ApplicationUser?> GetCurrentAsync()
    {
        var state = await authProvider.GetAuthenticationStateAsync();

        return state.User.Identity?.IsAuthenticated == true
            ? await userManager.GetUserAsync(state.User)
            : null;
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

    public Task<bool> IsInRoleAsync(ApplicationUser user, string role) =>
        userManager.IsInRoleAsync(user, role);

    private async Task<ApplicationUser?> RequireRoleAsync(ApplicationUser? user, string[] roles)
    {
        if (user is null)
            return null;

        foreach (var role in roles)
            if (await userManager.IsInRoleAsync(user, role))
                return user;

        logger.LogWarning("Access denied: user {UserId} lacks any of the roles {Roles}.", user.Id, string.Join('/', roles));
        return null;
    }
}
