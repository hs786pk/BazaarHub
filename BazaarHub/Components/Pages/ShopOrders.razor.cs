using BazaarHub.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using System.Security.Claims;

namespace BazaarHub.Components.Pages
{
    public partial class ShopOrders
    {
        [Inject] private ILogger<ShopOrders> Logger { get; set; } = default!;

        private string userId = string.Empty;
        private string? message;
        private bool messageIsError;
        private bool busy;
        private List<Order> orders = new();

        protected override async Task OnInitializedAsync()
        {
            var state = await AuthProvider.GetAuthenticationStateAsync();
            userId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            await Reload();
        }

        private async Task Reload()
        {
            if (string.IsNullOrEmpty(userId)) return;
            orders = await Orders.GetForShopkeeperAsync(userId);
        }

        private async Task Fulfill(int orderId) => await Act(orderId, fulfill: true);

        private async Task Cancel(int orderId) => await Act(orderId, fulfill: false);

        private async Task Act(int orderId, bool fulfill)
        {
            if (busy || string.IsNullOrEmpty(userId) || orderId <= 0) return;
            busy = true;
            try
            {
                var result = fulfill
                    ? await Orders.FulfillAsync(userId, orderId)
                    : await Orders.CancelByShopkeeperAsync(userId, orderId);
                message = result.Message;
                messageIsError = !result.Ok;
                await Reload();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to {Action} order {OrderId} for shopkeeper {UserId}.",
                    fulfill ? "fulfill" : "cancel", orderId, userId);
                message = "We could not update the order. Please try again.";
                messageIsError = true;
            }
            finally
            {
                busy = false;
            }
        }
    }
}
