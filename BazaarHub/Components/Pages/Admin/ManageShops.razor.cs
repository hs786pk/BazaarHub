using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using System.Security.Claims;

namespace BazaarHub.Components.Pages.Admin
{
    public partial class ManageShops
    {
        [Inject] private AuthenticationStateProvider AuthStateProvider { get; set; } = default!;
        [Inject] private IShopService Shops { get; set; } = default!;

        List<Shop> shops = new();
        string adminId = "";
        string newShopName = "";
        string newShopLocation = "";
        string? errorMessage;
        string? successMessage;
        int? pendingDeleteId;

        protected override async Task OnInitializedAsync()
        {
            var state = await AuthStateProvider.GetAuthenticationStateAsync();
            adminId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

            await LoadShops();
        }

        async Task LoadShops()
        {
            errorMessage = null;
            shops = await Shops.GetAllAsync(adminId);

            if (shops.Count == 0 && string.IsNullOrEmpty(adminId))
                errorMessage = "You are not authorized to manage shops.";
        }

        async Task AddShop()
        {
            errorMessage = successMessage = null;

            var result = await Shops.CreateAsync(adminId, newShopName, newShopLocation);
            if (!result.Ok)
            {
                errorMessage = result.Message;
                return;
            }

            successMessage = result.Message;
            newShopName = "";
            newShopLocation = "";
            await LoadShops();
        }

        void RequestDelete(int shopId)
        {
            pendingDeleteId = shopId;
            errorMessage = successMessage = null;
        }

        void CancelDelete() => pendingDeleteId = null;

        async Task ConfirmDelete(int shopId)
        {
            errorMessage = successMessage = null;

            if (pendingDeleteId != shopId)
            {
                errorMessage = "Invalid shop selection.";
                pendingDeleteId = null;
                return;
            }

            pendingDeleteId = null;
            var result = await Shops.DeleteAsync(adminId, shopId);

            if (!result.Ok)
            {
                errorMessage = result.Message;
                return;
            }

            successMessage = result.Message;
            await LoadShops();
        }
    }
}
