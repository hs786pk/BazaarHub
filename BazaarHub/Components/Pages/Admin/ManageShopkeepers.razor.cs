using BazaarHub.Data;
using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using System.Security.Claims;

namespace BazaarHub.Components.Pages.Admin
{
    public partial class ManageShopkeepers : IDisposable
    {
        [Inject] private AuthenticationStateProvider AuthenticationStateProvider { get; set; } = default!;
        [Inject] private IShopkeeperAdminService Admin { get; set; } = default!;

        // Cancelled when the admin leaves the page. Blazor ignores the cancelled
        // task of a lifecycle method or event handler, so no extra catch is needed.
        private readonly CancellationTokenSource cts = new();

        List<Shop> allShops = new();
        List<ApplicationUser> shopkeepers = new();
        List<ShopAssignment> allAssignments = new();

        string newEmail = "";
        string newPassword = "";
        List<int> selectedShopIds = new();

        string? errorMessage;
        string? successMessage;
        string adminId = "";

        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }

        protected override async Task OnInitializedAsync()
        {
            var state = await AuthenticationStateProvider.GetAuthenticationStateAsync();
            adminId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
            await LoadData();
        }

        async Task LoadData()
        {
            errorMessage = null;

            var overview = await Admin.GetOverviewAsync(adminId, cts.Token);
            allShops = overview.Shops;
            shopkeepers = overview.Shopkeepers;
            allAssignments = overview.Assignments;

            if (string.IsNullOrEmpty(adminId) && allShops.Count == 0)
                errorMessage = "You are not authorized to access this page.";
        }

        void OnShopSelectionChanged(ChangeEventArgs e)
        {
            errorMessage = null;

            if (e.Value is not string[] values)
            {
                selectedShopIds = new();
                return;
            }

            var parsedIds = new List<int>();
            foreach (var value in values)
            {
                if (!int.TryParse(value, out var shopId) || shopId <= 0)
                {
                    selectedShopIds = new();
                    errorMessage = "Invalid shop selection.";
                    return;
                }
                parsedIds.Add(shopId);
            }

            selectedShopIds = parsedIds.Distinct().ToList();
        }

        async Task CreateShopkeeper()
        {
            errorMessage = successMessage = null;

            var result = await Admin.CreateAsync(adminId, newEmail, newPassword, selectedShopIds, cts.Token);
            if (!result.Ok)
            {
                errorMessage = result.Message;
                return;
            }

            successMessage = result.Message;
            newEmail = "";
            newPassword = "";
            selectedShopIds = new();
            await LoadData();
        }

        List<ShopAssignment> GetAssignments(string userId) =>
            allAssignments.Where(a => a.ShopkeeperId == userId).ToList();

        string GetShopName(int shopId) =>
            allShops.FirstOrDefault(s => s.Id == shopId)?.Name ?? "(unknown shop)";

        async Task RemoveAssignment(ShopAssignment assignment)
        {
            errorMessage = successMessage = null;

            if (assignment is null || assignment.Id <= 0)
            {
                errorMessage = "Invalid shop assignment.";
                return;
            }

            var result = await Admin.RemoveAssignmentAsync(adminId, assignment.Id, cts.Token);
            if (!result.Ok)
            {
                errorMessage = result.Message;
                await LoadData();
                return;
            }

            successMessage = result.Message;
            await LoadData();
        }
    }
}
