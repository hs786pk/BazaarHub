using BazaarHub.Data;
using BazaarHub.Models;
using Xunit;

namespace BazaarHub.Tests;

public sealed class ProductApprovalTests : IDisposable
{
    private readonly ProductTestKit _kit = new();
    public void Dispose() => _kit.Dispose();

    private async Task<ProductStatus> StatusAsync(int id) => (await _kit.ItemAsync(id)).Status;

    // Draft product with an image, already submitted for approval.
    private async Task<(string Keeper, int Shop, int Item, string Admin)> PendingAsync()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var admin = await _kit.NewUserAsync(AppRoles.Admin);
        var id = await _kit.CreateProductAsync(k, shop);
        await _kit.AddImageRowAsync(id);

        var r = await _kit.Do(k, p => p.SubmitForApprovalAsync(k, id));
        Assert.True(r.Ok, r.Message);
        return (k, shop, id, admin);
    }

    [Fact]
    public async Task Submitting_needs_a_description_and_an_image()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var noImage = await _kit.CreateProductAsync(k, shop, ProductTestKit.Input("A", "A-1"));
        var noDescription = ProductTestKit.Input("B", "B-1");
        noDescription.ShortDescription = null;
        var noDesc = await _kit.CreateProductAsync(k, shop, noDescription);
        await _kit.AddImageRowAsync(noDesc);

        var a = await _kit.Do(k, p => p.SubmitForApprovalAsync(k, noImage));
        var b = await _kit.Do(k, p => p.SubmitForApprovalAsync(k, noDesc));

        Assert.False(a.Ok);
        Assert.Contains("image", a.Message);
        Assert.False(b.Ok);
        Assert.Contains("description", b.Message);
        Assert.Equal(ProductStatus.Draft, await StatusAsync(noImage));
    }

    // 13
    [Fact]
    public async Task Admin_can_approve_a_pending_product()
    {
        var (_, _, id, admin) = await PendingAsync();
        using var actor = _kit.As(admin);
        Assert.Contains(await actor.Products.GetPendingApprovalAsync(admin), i => i.Id == id);

        var r = await actor.Products.ApproveAsync(admin, id);

        Assert.True(r.Ok, r.Message);
        Assert.Equal(ProductStatus.Active, await StatusAsync(id));
        Assert.Empty(await actor.Products.GetPendingApprovalAsync(admin));
    }

    // 13
    [Fact]
    public async Task Admin_can_reject_with_a_reason_which_is_stored()
    {
        var (_, _, id, admin) = await PendingAsync();

        var r = await _kit.Do(admin, p => p.RejectAsync(admin, id, "  Photo is blurry  "));

        Assert.True(r.Ok, r.Message);
        var item = await _kit.ItemAsync(id);
        Assert.Equal(ProductStatus.Rejected, item.Status);
        Assert.Equal("Photo is blurry", item.RejectionReason);
    }

    // 13
    [Fact]
    public async Task Rejection_needs_a_reason_within_the_length_limit()
    {
        var (_, _, id, admin) = await PendingAsync();

        var none = await _kit.Do(admin, p => p.RejectAsync(admin, id, "   "));
        var tooLong = await _kit.Do(admin, p => p.RejectAsync(admin, id,
            new string('x', ProductLimits.RejectionReasonMaxLength + 1)));

        Assert.False(none.Ok);
        Assert.False(tooLong.Ok);
        Assert.Equal(ProductStatus.PendingApproval, await StatusAsync(id));
    }

    // 13
    [Fact]
    public async Task Only_admins_can_review_products()
    {
        var (k, _, id, _) = await PendingAsync();
        var customer = await _kit.NewUserAsync(AppRoles.Customer);

        Assert.False((await _kit.Do(k, p => p.ApproveAsync(k, id))).Ok);
        Assert.False((await _kit.Do(customer, p => p.ApproveAsync(customer, id))).Ok);
        Assert.False((await _kit.Do(k, p => p.RejectAsync(k, id, "nope"))).Ok);
        Assert.False((await _kit.Do(null, p => p.ApproveAsync(k, id))).Ok);

        using var actor = _kit.As(k);
        Assert.Empty(await actor.Products.GetPendingApprovalAsync(k));
        Assert.Equal(ProductStatus.PendingApproval, await StatusAsync(id));
    }

    // 13
    [Fact]
    public async Task Only_pending_products_can_be_reviewed()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var admin = await _kit.NewUserAsync(AppRoles.Admin);
        var draft = await _kit.CreateProductAsync(k, shop);

        var approve = await _kit.Do(admin, p => p.ApproveAsync(admin, draft));
        var reject = await _kit.Do(admin, p => p.RejectAsync(admin, draft, "reason"));

        Assert.False(approve.Ok);
        Assert.False(reject.Ok);
        Assert.Equal(ProductStatus.Draft, await StatusAsync(draft));
    }

    // 14
    [Fact]
    public async Task Rejected_product_can_be_corrected_and_resubmitted()
    {
        var (k, _, id, admin) = await PendingAsync();
        await _kit.Do(admin, p => p.RejectAsync(admin, id, "Fix the title"));

        var fix = await _kit.Do(k, p => p.UpdateAsync(k, id, ProductTestKit.Input("Better Lamp", "LAMP-1")));
        Assert.True(fix.Ok, fix.Message);
        var corrected = await _kit.ItemAsync(id);
        Assert.Equal(ProductStatus.Draft, corrected.Status);          // back to draft
        Assert.Null(corrected.RejectionReason);                        // reason cleared

        var resubmit = await _kit.Do(k, p => p.SubmitForApprovalAsync(k, id));
        Assert.True(resubmit.Ok, resubmit.Message);
        Assert.Equal(ProductStatus.PendingApproval, await StatusAsync(id));

        var approve = await _kit.Do(admin, p => p.ApproveAsync(admin, id));
        Assert.True(approve.Ok, approve.Message);
        Assert.Equal(ProductStatus.Active, await StatusAsync(id));
    }

    // 14
    [Fact]
    public async Task Rejected_product_can_be_resubmitted_without_changes()
    {
        var (k, _, id, admin) = await PendingAsync();
        await _kit.Do(admin, p => p.RejectAsync(admin, id, "Try again"));

        var r = await _kit.Do(k, p => p.SubmitForApprovalAsync(k, id));

        Assert.True(r.Ok, r.Message);
        Assert.Equal(ProductStatus.PendingApproval, await StatusAsync(id));
    }

    // 15
    [Theory]
    [InlineData(ProductStatus.Draft)]
    [InlineData(ProductStatus.PendingApproval)]
    [InlineData(ProductStatus.Rejected)]
    [InlineData(ProductStatus.Archived)]
    public async Task Products_that_are_not_active_cannot_be_purchased(ProductStatus status)
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var customer = await _kit.NewUserAsync(AppRoles.Customer);
        var id = await _kit.CreateProductAsync(k, shop);
        await _kit.SetStatusAsync(id, status);

        using var buyer = _kit.As(customer);
        var r = await buyer.Orders.PlaceAsync(customer, id, 1);

        Assert.False(r.Ok);
        Assert.Equal(0, await _kit.Db.OrderCountAsync());
        Assert.Equal(5, await _kit.Db.StockAsync(id));
    }

    // 15
    [Fact]
    public async Task A_product_becomes_purchasable_once_approved()
    {
        var (_, _, id, admin) = await PendingAsync();
        var customer = await _kit.NewUserAsync(AppRoles.Customer);
        using var buyer = _kit.As(customer);

        Assert.False((await buyer.Orders.PlaceAsync(customer, id, 1)).Ok);   // still pending

        Assert.True((await _kit.Do(admin, p => p.ApproveAsync(admin, id))).Ok);

        var r = await buyer.Orders.PlaceAsync(customer, id, 1);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(4, await _kit.Db.StockAsync(id));
    }
}