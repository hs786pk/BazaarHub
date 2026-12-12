using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Components.Pages
{
    public partial class MakeSale
    {
        [CascadingParameter]
        private Task<AuthenticationState>? AuthState { get; set; }

        [Inject]
        private BazaarHub.Services.ISaleService SaleService { get; set; } = default!;

        [Inject]
        private BazaarHub.Services.IShopAccessService ShopAccess { get; set; } = default!;

        List<Shop> myShops = new();
        List<Item> items = new();
        List<ProductVariant> variants = new();

        int selectedShopId = 0;
        int selectedItemId = 0;
        int selectedVariantId = 0;
        string quantity = "";

        string? errorMessage;
        string? successMessage;

        private async Task<BazaarHub.Data.ApplicationUser?> GetCurrentShopkeeperAsync()
        {
            if (AuthState is null)
                return null;

            var authState = await AuthState;
            var user = await UserManager.GetUserAsync(authState.User);

            if (user is null || !await UserManager.IsInRoleAsync(user, AppRoles.Shopkeeper))
                return null;

            return user;
        }

        private Task<bool> IsAssignedToShopAsync(string userId, int shopId)
            => ShopAccess.IsShopkeeperAssignedAsync(userId, shopId);

        protected override async Task OnInitializedAsync()
        {
            var user = await GetCurrentShopkeeperAsync();

            if (user is null)
            {
                errorMessage = "You are not authorized to make sales.";
                return;
            }

            var assignedShopIds = await ShopAccess.GetAssignedShopIdsAsync(user.Id);

            myShops = assignedShopIds.Count == 0
                ? new List<Shop>()
                : await DbContext.Shops
                    .AsNoTracking()
                    .Where(s => assignedShopIds.Contains(s.Id))
                    .OrderBy(s => s.Name)
                    .ToListAsync();
        }

        async Task LoadItems()
        {
            errorMessage = null;
            successMessage = null;
            selectedItemId = 0;
            selectedVariantId = 0;
            variants = new();

            var user = await GetCurrentShopkeeperAsync();

            if (user is null)
            {
                items = new();
                errorMessage = "You are not authorized to view these items.";
                return;
            }

            if (selectedShopId <= 0 ||
                !await IsAssignedToShopAsync(user.Id, selectedShopId))
            {
                items = new();
                selectedShopId = 0;
                errorMessage = "You are not assigned to the selected shop.";
                return;
            }

            items = await DbContext.Items
                .AsNoTracking()
                .Where(i => i.ShopId == selectedShopId)
                .OrderBy(i => i.Name)
                .ToListAsync();
        }

        async Task LoadVariants()
        {
            errorMessage = null;
            successMessage = null;
            selectedVariantId = 0;

            variants = selectedItemId > 0
                ? await DbContext.ProductVariants
                    .AsNoTracking()
                    .Where(v => v.ItemId == selectedItemId && v.IsActive)
                    .OrderBy(v => v.SKU)
                    .ToListAsync()
                : new();
        }

        async Task ConfirmSale()
        {
            errorMessage = null;
            successMessage = null;

            // The page only parses the text box; the service validates the value.
            var input = quantity?.Trim() ?? "";
            var qty = input.Length is > 0 and <= 10 && int.TryParse(input, out var parsed) ? parsed : 0;

            var result = await SaleService.RecordAsync(
                selectedShopId,
                selectedItemId,
                selectedVariantId > 0 ? selectedVariantId : null,
                qty);

            if (!result.Ok)
            {
                errorMessage = result.Message;
                return;
            }

            selectedItemId = 0;
            selectedVariantId = 0;
            quantity = "";

            await LoadItems();

            // Set after LoadItems so the success message is not cleared by the reload.
            successMessage = result.Message;
        }
    }
}
