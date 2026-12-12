using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;

namespace BazaarHub.Components.Pages
{
    public partial class SalesHistory
    {
        [Inject] private ISaleService SalesService { get; set; } = default!;

        List<Sale> sales = new();
        long totalItemsSold = 0;
        decimal totalRevenue = 0;

        protected override async Task OnInitializedAsync()
        {
            // Aggregates reflect the loaded recent window only.
            sales = await SalesService.GetHistoryAsync();

            totalItemsSold = sales.Sum(s => (long)s.QuantitySold);
            totalRevenue = sales.Sum(s => s.TotalPrice);
        }
    }
}
