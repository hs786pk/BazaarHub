using Microsoft.AspNetCore.Components;
using BazaarHub.Data;

namespace BazaarHub.Components.Account.Pages.Manage
{
    public partial class GenerateRecoveryCodes
    {
        private string? message;
        private ApplicationUser? user;
        private IEnumerable<string>? recoveryCodes;

        [CascadingParameter]
        private HttpContext HttpContext { get; set; } = default!;

        protected override async Task OnInitializedAsync()
        {
            user = await UserManager.GetUserAsync(HttpContext.User);
            if (user is null)
            {
                RedirectManager.RedirectToInvalidUser(UserManager, HttpContext);
                return;
            }

            var isTwoFactorEnabled = await UserManager.GetTwoFactorEnabledAsync(user);
            if (!isTwoFactorEnabled)
            {
                throw new InvalidOperationException("Cannot generate recovery codes for user because they do not have 2FA enabled.");
            }
        }

        private async Task OnSubmitAsync()
        {
            if (user is null)
            {
                RedirectManager.RedirectToInvalidUser(UserManager, HttpContext);
                return;
            }

            var userId = await UserManager.GetUserIdAsync(user);
            recoveryCodes = await UserManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
            message = "You have generated new recovery codes.";

            Logger.LogInformation("User with ID '{UserId}' has generated new 2FA recovery codes.", userId);
        }
    }
}
