using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using System.Security.Claims;

namespace BazaarHub.Components.Pages.Admin
{
    public partial class ProductApprovals
    {
        private const int PageSize = 20;

        [Inject] private AuthenticationStateProvider AuthProvider { get; set; } = default!;
        [Inject] private IProductService Products { get; set; } = default!;
        [Inject] private ILogger<ProductApprovals> Logger { get; set; } = default!;

        private string userId = string.Empty;
        private string? message;
        private bool messageIsError;
        private bool busy;
        private int? rejectingId;
        private string rejectReason = string.Empty;
        private List<Item> products = new();
        private int currentPage = 1;
        private int totalItems;

        private int TotalPages => Math.Max(1, (int)Math.Ceiling(totalItems / (double)PageSize));

        protected override async Task OnInitializedAsync()
        {
            var state = await AuthProvider.GetAuthenticationStateAsync();
            userId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            await Reload();
        }

        private async Task Reload()
        {
            if (string.IsNullOrEmpty(userId)) return;
            var result = await Products.GetPendingApprovalAsync(userId, currentPage, PageSize);
            products = result.Items;
            totalItems = result.Total;
            currentPage = result.Page;
        }

        private async Task GoToPage(int target)
        {
            if (busy || target < 1 || target > TotalPages) return;

            busy = true;
            try
            {
                currentPage = target;
                rejectingId = null;
                message = null;
                await Reload();
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to load approvals page {Page} for admin {UserId}.", target, userId);
                message = "Could not load that page. Please try again.";
                messageIsError = true;
            }
            finally
            {
                busy = false;
            }
        }

        private Task Approve(int id) => Run(() => Products.ApproveAsync(userId, id));

        private void StartReject(int id)
        {
            rejectingId = id;
            rejectReason = string.Empty;
            message = null;
        }

        private void CancelReject() => rejectingId = null;

        private async Task ConfirmReject(int id)
        {
            if (rejectingId != id) return;

            if (await Run(() => Products.RejectAsync(userId, id, rejectReason)))
                rejectingId = null;
        }

        private async Task<bool> Run(Func<Task<Result<Item>>> action)
        {
            if (busy || string.IsNullOrEmpty(userId)) return false;
            busy = true;
            try
            {
                var result = await action();
                message = result.Message;
                messageIsError = !result.Ok;
                await Reload();
                return result.Ok;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Approval action failed for admin {UserId}.", userId);
                message = "We could not update the product. Please try again.";
                messageIsError = true;
                return false;
            }
            finally
            {
                busy = false;
            }
        }

        private static string? ThumbUrl(Item i)
        {
            var primary = i.Images.FirstOrDefault(p => p.IsPrimary);
            return primary is null ? null : ProductImageService.UrlFor(primary.ThumbnailPath);
        }
    }
}
