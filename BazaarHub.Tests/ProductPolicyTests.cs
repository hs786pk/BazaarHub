using BazaarHub.Data;
using BazaarHub.Models;
using Xunit;

namespace BazaarHub.Tests;

public sealed class ProductPolicyTests : IDisposable
{
    private readonly ProductTestKit _kit = new();
    public void Dispose() => _kit.Dispose();

    private async Task<(string Keeper, int Id)> ActiveAsync()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var id = await _kit.CreateProductAsync(k, shop);
        await _kit.SetStatusAsync(id, ProductStatus.Active);
        return (k, id);
    }

    private async Task<ProductStatus> StatusAsync(int id) => (await _kit.ItemAsync(id)).Status;

    [Fact]
    public async Task Price_and_stock_changes_keep_an_active_product_active()
    {
        var (k, id) = await ActiveAsync();
        var input = ProductTestKit.Input();
        input.Price = 250m;
        input.Stock = 99;

        var r = await _kit.Do(k, p => p.UpdateAsync(k, id, input));

        Assert.True(r.Ok, r.Message);
        Assert.Equal(ProductStatus.Active, await StatusAsync(id));
    }

    [Fact]
    public async Task Title_change_sends_an_active_product_back_for_approval()
    {
        var (k, id) = await ActiveAsync();

        var r = await _kit.Do(k, p => p.UpdateAsync(k, id, ProductTestKit.Input("New Lamp", "LAMP-1")));

        Assert.True(r.Ok, r.Message);
        Assert.Equal(ProductStatus.PendingApproval, await StatusAsync(id));
    }

    [Fact]
    public async Task Admin_edits_do_not_need_reapproval()
    {
        var (_, id) = await ActiveAsync();
        var admin = await _kit.NewUserAsync(AppRoles.Admin);

        var r = await _kit.Do(admin, p => p.UpdateAsync(admin, id, ProductTestKit.Input("Renamed", "LAMP-1")));

        Assert.True(r.Ok, r.Message);
        Assert.Equal(ProductStatus.Active, await StatusAsync(id));
    }

    [Fact]
    public async Task Image_upload_on_an_active_product_needs_reapproval()
    {
        var (k, id) = await ActiveAsync();

        var r = await _kit.Do(k, p => p.AddImageAsync(k, id, TestImages.Png(300, 300)));

        Assert.True(r.Ok, r.Message);
        Assert.Equal(ProductStatus.PendingApproval, await StatusAsync(id));
    }

    [Fact]
    public async Task Archived_products_reject_image_changes()
    {
        var (k, id) = await ActiveAsync();
        await _kit.SetStatusAsync(id, ProductStatus.Archived);

        var r = await _kit.Do(k, p => p.AddImageAsync(k, id, TestImages.Png(300, 300)));

        Assert.False(r.Ok);
        Assert.Contains("Reactivate", r.Message);
    }

    [Fact]
    public async Task Deleting_a_product_removes_its_image_files()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var id = await _kit.CreateProductAsync(k, shop);
        Assert.True((await _kit.Do(k, p => p.AddImageAsync(k, id, TestImages.Png(300, 300)))).Ok);
        var dir = Path.Combine(_kit.ImageRoot, id.ToString());
        Assert.Equal(2, Directory.GetFiles(dir).Length);

        var r = await _kit.Do(k, p => p.DeleteAsync(k, id));

        Assert.True(r.Ok, r.Message);
        Assert.False(await _kit.ItemExistsAsync(id));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task Admin_created_products_start_as_drafts_and_need_an_image_to_submit()
    {
        var shop = await _kit.AddShopAsync("Main");
        var admin = await _kit.NewUserAsync(AppRoles.Admin);

        var id = await _kit.CreateProductAsync(admin, shop);
        Assert.Equal(ProductStatus.Draft, await StatusAsync(id));

        var noImage = await _kit.Do(admin, p => p.SubmitForApprovalAsync(admin, id));
        Assert.False(noImage.Ok);
        Assert.Contains("image", noImage.Message);

        await _kit.AddImageRowAsync(id);
        Assert.True((await _kit.Do(admin, p => p.SubmitForApprovalAsync(admin, id))).Ok);
        Assert.True((await _kit.Do(admin, p => p.ApproveAsync(admin, id))).Ok);
        Assert.Equal(ProductStatus.Active, await StatusAsync(id));
    }
}