using BazaarHub.Data;
using BazaarHub.Models;
using BazaarHub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using System.Security.Claims;

namespace BazaarHub.Components.Pages
{
    public partial class ProductEditor : IDisposable
    {
        [Parameter] public int? Id { get; set; }

        [Inject] private AuthenticationStateProvider AuthProvider { get; set; } = default!;
        [Inject] private IProductService Products { get; set; } = default!;
        [Inject] private IShopAccessService ShopAccess { get; set; } = default!;
        [Inject] private NavigationManager Nav { get; set; } = default!;
        [Inject] private ILogger<ProductEditor> Logger { get; set; } = default!;

        // Cancelled when the user leaves the page, so in-flight work (including uploads) stops.
        private readonly CancellationTokenSource cts = new();

        private string userId = string.Empty;
        private int lastKey = -1;
        private int shopId;
        private bool busy;
        private bool notFound;
        private string? message;
        private bool messageIsError;

        private Item? current;
        private ProductInput input = new();
        private List<ProductImage> images = new();
        private List<Shop> shops = new();

        private bool CanSubmit =>
            current is not null && current.Status is ProductStatus.Draft or ProductStatus.Rejected;

        private string StatusLabel => current?.Status == ProductStatus.PendingApproval
            ? "Pending approval"
            : current?.Status.ToString() ?? "";

        // Reuses the existing order status colours.
        private string StatusClass => current?.Status switch
        {
            ProductStatus.PendingApproval => "status-placed",
            ProductStatus.Active => "status-fulfilled",
            ProductStatus.Rejected or ProductStatus.Archived => "status-cancelled",
            _ => ""
        };

        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }

        protected override async Task OnParametersSetAsync()
        {
            var key = Id ?? 0;
            if (key == lastKey) return;
            lastKey = key;

            if (string.IsNullOrEmpty(userId))
            {
                var state = await AuthProvider.GetAuthenticationStateAsync();
                userId = state.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            }

            message = null;
            notFound = false;

            if (Id is null)
            {
                current = null;
                input = new ProductInput();
                images = new();
                await LoadShops();
                return;
            }

            await Reload(resetForm: true);
        }

        private async Task LoadShops()
        {
            shops = await ShopAccess.GetAssignedShopsAsync(userId, cts.Token);

            if (shops.Count == 1)
                shopId = shops[0].Id;
        }

        // Ownership is checked by the service; a foreign product returns null.
        private async Task Reload(bool resetForm)
        {
            var item = await Products.GetForEditAsync(userId, Id!.Value, cts.Token);
            if (item is null)
            {
                notFound = true;
                current = null;
                return;
            }

            current = item;
            images = item.Images.OrderBy(i => i.SortOrder).ToList();
            if (resetForm)
                input = ProductInput.FromItem(item);
        }

        private async Task Save()
        {
            if (busy) return;
            busy = true;
            try
            {
                if (current is null)
                {
                    var created = await Products.CreateAsync(userId, shopId, input, cts.Token);
                    if (created.Ok && created.Value is not null)
                    {
                        Nav.NavigateTo($"/shopkeeper/products/{created.Value.Id}");
                        return;
                    }

                    Show(created);
                    return;
                }

                var result = await Products.UpdateAsync(userId, current.Id, input, cts.Token);
                if (result.Ok)
                    await Reload(resetForm: true);

                Show(result);
            }
            catch (OperationCanceledException)
            {
                // Page was left; an unfinished save is not committed.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to save product {ItemId} for user {UserId}.", current?.Id, userId);
                Fail("We could not save the product. Please try again.");
            }
            finally
            {
                busy = false;
            }
        }

        private async Task SubmitForApproval()
        {
            if (busy || current is null) return;
            busy = true;
            try
            {
                var result = await Products.SubmitForApprovalAsync(userId, current.Id, cts.Token);
                if (result.Ok)
                    await Reload(resetForm: false);
                Show(result);
            }
            catch (OperationCanceledException)
            {
                // Page was left.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to submit product {ItemId} for user {UserId}.", current.Id, userId);
                Fail("We could not submit the product. Please try again.");
            }
            finally
            {
                busy = false;
            }
        }

        private async Task Upload(InputFileChangeEventArgs e)
        {
            if (busy || current is null) return;
            busy = true;
            try
            {
                var uploaded = 0;
                string? error = null;

                foreach (var file in e.GetMultipleFiles(ProductLimits.MaxImagesPerProduct))
                {
                    if (file.Size > ValidationLimits.MaxImageBytes)
                    {
                        error = $"{file.Name} is larger than {ValidationLimits.MaxImageBytes / 1024 / 1024} MB.";
                        break;
                    }

                    await using var stream = file.OpenReadStream(ValidationLimits.MaxImageBytes);
                    var result = await Products.AddImageAsync(userId, current.Id, stream, cts.Token);
                    if (!result.Ok)
                    {
                        error = result.Message;
                        break;
                    }
                    uploaded++;
                }

                await Reload(resetForm: false);

                if (error is not null)
                    Fail(error);
                else if (uploaded > 0)
                    Show(Result<Item>.Success($"{uploaded} image(s) uploaded."));
            }
            catch (OperationCanceledException)
            {
                // Page was left; the service removes any partly written image files.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException or IOException)
            {
                Logger.LogError(ex, "Failed to upload images for product {ItemId}, user {UserId}.", current.Id, userId);
                Fail("We could not upload the image(s). Please try again.");
            }
            finally
            {
                busy = false;
            }
        }

        private Task MakePrimary(int imageId) =>
            ImageAction(() => Products.SetPrimaryImageAsync(userId, current!.Id, imageId, cts.Token));

        private Task DeleteImage(int imageId) =>
            ImageAction(() => Products.DeleteImageAsync(userId, imageId, cts.Token));

        private async Task ImageAction(Func<Task<Result<Item>>> action)
        {
            if (busy || current is null) return;
            busy = true;
            var itemId = current.Id;
            try
            {
                var result = await action();
                await Reload(resetForm: false);
                Show(result);
            }
            catch (OperationCanceledException)
            {
                // Page was left; the service restores the product status if needed.
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                Logger.LogError(ex, "Failed to update an image on product {ItemId}, user {UserId}.", itemId, userId);
                Fail("We could not update the image. Please try again.");
            }
            finally
            {
                busy = false;
            }
        }

        private void AddAttribute() => input.Attributes.Add(new AttributeInput());
        private void RemoveAttribute(AttributeInput a) => input.Attributes.Remove(a);
        private void AddVariant() => input.Variants.Add(new VariantInput());
        private void RemoveVariant(VariantInput v) => input.Variants.Remove(v);

        private static string ImageUrl(ProductImage i) => ProductImageService.UrlFor(i.ThumbnailPath);

        private void Show(Result<Item> result)
        {
            message = result.Message;
            messageIsError = !result.Ok;
        }

        private void Fail(string text)
        {
            message = text;
            messageIsError = true;
        }
    }
}
