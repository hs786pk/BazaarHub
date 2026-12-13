using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using System.Security.Claims;

namespace BazaarHub.Components.Pages
{
    public partial class MyProducts : IDisposable
    {
        private const int PageSize = 25;

        [Inject] private AuthenticationStateProvider AuthProvider { get; set; } = default!;
        [Inject] private IProductService Products { get; set; } = default!;
        [Inject] private ILogger<MyProducts> Logger { get; set; } = default!;

        // Cancelled when the user leaves the page, so in-flight queries stop.
        private readonly CancellationTokenSource cts = new();

        private string userId = string.Empty;
        private string? message;
        private bool messageIsError;
        private bool busy;
        private int? pendingDeleteId;
        private List<Item> products = new();
        private int page = 1;
        private int totalItems;

        private int TotalPages => Math.Max(1, (int)Math.Ceiling(totalItems / (double)PageSize));

        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }

        protected override async Task OnInitializedAsync()
        {
            var state = await AuthProvider.GetAuthenticationStateAsync();
            userId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            await Reload();
        }

        private async Task Reload()
        {
            if (string.IsNullOrEmpty(userId)) return;
            var result = await Products.GetMyProductsAsync(userId, page, PageSize, cts.Token);
            products = result.Items;
            totalItems = result.Total;
            page = result.Page;
        }

        private async Task GoToPage(int target)
        {
            if (busy || target < 1 || target > TotalPages) return;

            busy = true;
            try
            {
                page = target;
                pendingDeleteId = null;
                message = null;
                await Reload();
            }
            catch (OperationCanceledException)
            {
                // Page was left.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to load products page {Page} for user {UserId}.", target, userId);
                message = "Could not load that page. Please try again.";
                messageIsError = true;
            }
            finally
            {
                busy = false;
            }
        }

        private Task Submit(int id) => Run(() => Products.SubmitForApprovalAsync(userId, id, cts.Token));
        private Task Deactivate(int id) => Run(() => Products.DeactivateAsync(userId, id, cts.Token));
        private Task Reactivate(int id) => Run(() => Products.ReactivateAsync(userId, id, cts.Token));

        private void RequestDelete(int id)
        {
            pendingDeleteId = id;
            message = null;
        }

        private void CancelDelete() => pendingDeleteId = null;

        private async Task ConfirmDelete(int id)
        {
            if (pendingDeleteId != id) return;
            pendingDeleteId = null;
            await Run(() => Products.DeleteAsync(userId, id, cts.Token));
        }

        private async Task Run(Func<Task<Result<Item>>> action)
        {
            if (busy || string.IsNullOrEmpty(userId)) return;
            busy = true;
            try
            {
                var result = await action();
                message = result.Message;
                messageIsError = !result.Ok;
                await Reload();
            }
            catch (OperationCanceledException)
            {
                // Page was left; unfinished changes are rolled back by the service.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Product action failed for user {UserId}.", userId);
                message = "We could not update the product. Please try again.";
                messageIsError = true;
            }
            finally
            {
                busy = false;
            }
        }

        private static bool CanEdit(Item i) => i.Status != ProductStatus.Archived;
        private static bool CanSubmit(Item i) => i.Status is ProductStatus.Draft or ProductStatus.Rejected;
        private static bool CanDeactivate(Item i) => i.Status == ProductStatus.Active;
        private static bool CanReactivate(Item i) => i.Status == ProductStatus.Archived;

        private static string? ThumbUrl(Item i)
        {
            var primary = i.Images.FirstOrDefault(p => p.IsPrimary);
            return primary is null ? null : ProductImageService.UrlFor(primary.ThumbnailPath);
        }

        private static string StatusLabel(Item i) => i.Status switch
        {
            ProductStatus.PendingApproval => "Pending approval",
            _ => i.Status.ToString()
        };

        private static string StatusClass(Item i) => i.Status switch
        {
            ProductStatus.PendingApproval => "status-placed",
            ProductStatus.Active => "status-fulfilled",
            ProductStatus.Rejected or ProductStatus.Archived => "status-cancelled",
            _ => ""
        };
    }
}
