using BazaarHub.Services;
using Microsoft.AspNetCore.Components;

namespace BazaarHub.Components.Pages
{
    public partial class SalesHistory : IDisposable
    {
        private const int PageSize = 25;

        [Inject] private ISaleService SalesService { get; set; } = default!;

        // Cancelled when the user leaves the page, so an in-flight load stops.
        private readonly CancellationTokenSource cts = new();

        private SalesPage history = SalesPage.Empty;
        private string? errorMessage;
        private bool busy;

        private int TotalPages => Math.Max(1, (int)Math.Ceiling(history.Total / (double)PageSize));

        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }

        protected override Task OnInitializedAsync() => LoadAsync(1);

        private async Task LoadAsync(int target)
        {
            if (busy) return;

            busy = true;
            try
            {
                var result = await SalesService.GetHistoryAsync(target, PageSize, cts.Token);

                // On failure the rows already shown stay on screen.
                errorMessage = result is null ? "Could not load sales history. Please try again." : null;
                history = result ?? history;
            }
            catch (OperationCanceledException)
            {
                // Page was left; nothing to update.
            }
            finally
            {
                busy = false;
            }
        }
    }
}
