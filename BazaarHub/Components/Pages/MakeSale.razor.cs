using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;

namespace BazaarHub.Components.Pages
{
    public partial class MakeSale : IDisposable
    {
        [Inject]
        private ISaleService Sales { get; set; } = default!;

        // Cancelled when the user leaves the page, so in-flight queries stop.
        private readonly CancellationTokenSource cts = new();

        List<Shop> myShops = new();
        List<Item> items = new();
        List<ProductVariant> variants = new();

        int selectedShopId = 0;
        int selectedItemId = 0;
        int selectedVariantId = 0;
        string quantity = "";

        string? errorMessage;
        string? successMessage;

        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }

        protected override async Task OnInitializedAsync()
        {
            try
            {
                myShops = await Sales.GetMyShopsAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Page was left; nothing to show.
            }
        }

        async Task LoadItems()
        {
            errorMessage = null;
            successMessage = null;
            selectedItemId = 0;
            selectedVariantId = 0;
            variants = new();

            // The service re-checks assignment; this only keeps the UI state consistent.
            if (!myShops.Any(s => s.Id == selectedShopId))
            {
                items = new();
                selectedShopId = 0;
                errorMessage = "You are not assigned to the selected shop.";
                return;
            }

            try
            {
                items = await Sales.GetShopItemsAsync(selectedShopId, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Page was left.
            }
        }

        async Task LoadVariants()
        {
            errorMessage = null;
            successMessage = null;
            selectedVariantId = 0;

            try
            {
                variants = selectedItemId > 0
                    ? await Sales.GetActiveVariantsAsync(selectedShopId, selectedItemId, cts.Token)
                    : new();
            }
            catch (OperationCanceledException)
            {
                // Page was left.
            }
        }

        async Task ConfirmSale()
        {
            errorMessage = null;
            successMessage = null;

            // The page only parses the text box; the service validates the value.
            var input = quantity?.Trim() ?? "";
            var qty = input.Length is > 0 and <= 10 && int.TryParse(input, out var parsed) ? parsed : 0;

            try
            {
                var result = await Sales.RecordAsync(
                    selectedShopId,
                    selectedItemId,
                    selectedVariantId > 0 ? selectedVariantId : null,
                    qty,
                    cts.Token);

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
            catch (OperationCanceledException)
            {
                // Page was left; a sale not yet committed is rolled back by the service.
            }
        }
    }
}
