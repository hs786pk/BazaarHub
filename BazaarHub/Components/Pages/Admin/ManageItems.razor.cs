using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using System.Security.Claims;

namespace BazaarHub.Components.Pages.Admin
{
    public partial class ManageItems : IDisposable
    {
        // Shops and category suggestions come from services, same as product changes.
        [Inject] private AuthenticationStateProvider AuthStateProvider { get; set; } = default!;
        [Inject] private IProductService Products { get; set; } = default!;
        [Inject] private IShopService Shops { get; set; } = default!;
        [Inject] private ILogger<ManageItems> Logger { get; set; } = default!;

        // Cancelled when the admin leaves the page.
        private readonly CancellationTokenSource cts = new();

        List<Shop> shops = new();
        List<Item> items = new();
        List<string> categorySuggestions = new();

        int selectedShopId = 0;
        string newItemName = "";
        string newItemPrice = "";
        string newItemStock = "";
        string newItemCategory = "";
        string newItemSubcategory = "";
        string newItemSku = "";
        string newItemBrand = "";
        string newItemShortDescription = "";
        string newItemFullDescription = "";
        string? errorMessage;
        string? successMessage;
        string adminId = "";
        int? pendingDeleteItemId;

        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }

        protected override async Task OnInitializedAsync()
        {
            var state = await AuthStateProvider.GetAuthenticationStateAsync();
            adminId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

            await Guard(async () =>
            {
                shops = await Shops.GetAllAsync(adminId, cts.Token);
                await LoadCategorySuggestions();
            });
        }

        // Ignores a cancel caused by leaving the page and turns database
        // failures into a logged, user-friendly message.
        private async Task Guard(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (OperationCanceledException)
            {
                // Page was left.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Item management action failed for admin {AdminId}.", adminId);
                successMessage = null;
                errorMessage = "Something went wrong while saving. Please try again.";
            }
        }

        private async Task LoadCategorySuggestions()
        {
            categorySuggestions = await Products.GetCategorySuggestionsAsync(adminId, cts.Token);
        }

        Task LoadItems() => Guard(LoadItemsCore);

        Task AddItem() => Guard(AddItemCore);

        Task UpdateItem(Item row) => Guard(() => UpdateItemCore(row));

        Task SubmitItem(int itemId) => Guard(() => SubmitItemCore(itemId));

        Task ConfirmDeleteItem(int itemId) => Guard(() => ConfirmDeleteItemCore(itemId));

        void RequestDeleteItem(int itemId)
        {
            pendingDeleteItemId = itemId;
            errorMessage = successMessage = null;
        }

        void CancelDeleteItem() => pendingDeleteItemId = null;

        private void Show(Result<Item> result)
        {
            errorMessage = result.Ok ? null : result.Message;
            successMessage = result.Ok ? result.Message : null;
        }

        async Task LoadItemsCore()
        {
            items = selectedShopId > 0
                ? await Products.GetShopProductsAsync(adminId, selectedShopId, cts.Token)
                : new();
        }

        async Task AddItemCore()
        {
            errorMessage = successMessage = null;

            if (!decimal.TryParse(newItemPrice?.Trim(), out var price))
            {
                errorMessage = "Enter a valid price.";
                return;
            }

            if (!int.TryParse(newItemStock?.Trim(), out var stock))
            {
                errorMessage = "Enter a valid stock quantity.";
                return;
            }

            var result = await Products.CreateAsync(adminId, selectedShopId, new ProductInput
            {
                Name = newItemName,
                SKU = newItemSku,
                Brand = newItemBrand,
                ShortDescription = newItemShortDescription,
                FullDescription = newItemFullDescription,
                Category = newItemCategory,
                Subcategory = newItemSubcategory,
                Price = price,
                Stock = stock
            }, cts.Token);

            Show(result);
            if (!result.Ok)
                return;

            newItemName = newItemPrice = newItemStock = newItemCategory = newItemSubcategory = "";
            newItemSku = newItemBrand = newItemShortDescription = newItemFullDescription = "";

            await LoadItemsCore();
            await LoadCategorySuggestions();
        }

        async Task UpdateItemCore(Item row)
        {
            errorMessage = successMessage = null;

            // Start from the stored product so variants and attributes are preserved.
            var stored = await Products.GetForEditAsync(adminId, row.Id, cts.Token);
            if (stored is null)
            {
                errorMessage = "The item was not found.";
                return;
            }

            var input = ProductInput.FromItem(stored);
            input.SKU = row.SKU;
            input.Brand = row.Brand;
            input.ShortDescription = row.ShortDescription;
            input.FullDescription = row.FullDescription;
            input.Category = row.Category;
            input.Subcategory = row.Subcategory;
            input.Price = row.Price;
            input.Stock = row.Stock;

            Show(await Products.UpdateAsync(adminId, row.Id, input, cts.Token));

            await LoadItemsCore();
            await LoadCategorySuggestions();
        }

        async Task SubmitItemCore(int itemId)
        {
            Show(await Products.SubmitForApprovalAsync(adminId, itemId, cts.Token));
            await LoadItemsCore();
        }

        async Task ConfirmDeleteItemCore(int itemId)
        {
            if (pendingDeleteItemId != itemId)
                return;

            pendingDeleteItemId = null;
            Show(await Products.DeleteAsync(adminId, itemId, cts.Token));
            await LoadItemsCore();
        }
    }
}
