using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using System.Security.Claims;

namespace BazaarHub.Components.Pages.Customer
{
    public partial class BuyerHome : IDisposable
    {
        private const int PageSize = 24;

        [Inject] private AuthenticationStateProvider AuthProvider { get; set; } = default!;
        [Inject] private IRecommendationService Recommender { get; set; } = default!;
        [Inject] private IOrderService Orders { get; set; } = default!;
        [Inject] private IProductService Products { get; set; } = default!;
        [Inject] private ILogger<BuyerHome> Logger { get; set; } = default!;

        // Cancelled when the user leaves the page, so in-flight queries stop.
        private readonly CancellationTokenSource cts = new();

        private string userId = string.Empty;
        private string search = string.Empty;
        private string selectedCategory = string.Empty;
        private string? message;
        private bool messageIsError;
        private bool busy;

        private List<Item> items = new();
        private List<string> categories = new();
        private List<ScoredItem> recommended = new();
        private int page = 1;
        private int totalItems;

        private int TotalPages => Math.Max(1, (int)Math.Ceiling(totalItems / (double)PageSize));

        private List<CatalogPiece> RecommendedPieces =>
            recommended.Select((r, i) => new CatalogPiece(r.Item, r.Reason, i + 1)).ToList();

        private List<CatalogPiece> FloorPieces =>
            items.Select((item, i) => new CatalogPiece(item, null, (page - 1) * PageSize + i + 1)).ToList();

        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }

        protected override async Task OnInitializedAsync()
        {
            var state = await AuthProvider.GetAuthenticationStateAsync();
            userId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

            try
            {
                categories = await Products.GetCatalogCategoriesAsync(userId, cts.Token);
                await LoadCatalog();
                await LoadRecommendations();
            }
            catch (OperationCanceledException)
            {
                // Page was left; nothing to show.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to load the storefront for user {UserId}.", userId);
                messageIsError = true;
                message = "We could not load the shop. Please refresh the page.";
            }
        }

        private async Task LoadCatalog()
        {
            var result = await Products.GetCatalogPageAsync(
                userId, search, selectedCategory, page, PageSize, cts.Token);
            items = result.Items;
            totalItems = result.Total;
            page = result.Page;
        }

        private Task ApplyFilters() => Browse(1);

        private Task GoToPage(int target) =>
            target < 1 || target > TotalPages ? Task.CompletedTask : Browse(target);

        // Reloads the catalog at the given page, with one busy guard for filters and paging.
        private async Task Browse(int targetPage)
        {
            if (busy) return;

            busy = true;
            try
            {
                page = targetPage;
                await LoadCatalog();
            }
            catch (OperationCanceledException)
            {
                // Page was left.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to load catalog page {Page} for user {UserId}.", targetPage, userId);
                messageIsError = true;
                message = "We could not load the products. Please try again.";
            }
            finally
            {
                busy = false;
            }
        }

        private async Task LoadRecommendations()
        {
            recommended = await Recommender.GetRecommendationsAsync(userId, 8, cts.Token);
        }

        private Task RecordView(Item item) => Act(item, InteractionType.View);

        private Task RecordSave(Item item) => Act(item, InteractionType.Wishlist);

        private Task PlaceOrder(BuyRequest request) => Buy(request);

        private async Task Act(Item item, InteractionType type)
        {
            if (busy || string.IsNullOrEmpty(userId) || item.Id <= 0) return;

            busy = true;
            try
            {
                await Recommender.RecordAsync(userId, item.Id, type, cts.Token);

                messageIsError = false;
                message = type switch
                {
                    InteractionType.Wishlist => $"{item.Name} saved.",
                    _ => $"Viewing {item.Name}."
                };

                await LoadRecommendations();
            }
            catch (OperationCanceledException)
            {
                // Page was left.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to record {Interaction} for item {ItemId}, user {UserId}.", type, item.Id, userId);
                messageIsError = true;
                message = "Could not record that action. Please try again.";
            }
            finally
            {
                busy = false;
            }
        }

        private async Task Buy(BuyRequest request)
        {
            if (busy || string.IsNullOrEmpty(userId) || request.Item.Id <= 0) return;

            busy = true;
            try
            {
                var result = await Orders.PlaceAsync(userId, request.Item.Id, 1, request.VariantId, cts.Token);
                message = result.Message;
                messageIsError = !result.Ok;

                await LoadCatalog();
                await LoadRecommendations();
            }
            catch (OperationCanceledException)
            {
                // Page was left; an uncommitted order is rolled back by the service.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to place order for item {ItemId}, user {UserId}.", request.Item.Id, userId);
                messageIsError = true;
                message = "We could not place your order. Please try again.";
            }
            finally
            {
                busy = false;
            }
        }

        private sealed record CatalogPiece(Item Item, string? Reason, int Index);
    }
}
