using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Services;

// Status changes, image changes and admin approval.
public sealed partial class ProductService
{
    // ---- Status changes (shopkeeper) ------------------------------------

    public Task<Result<Item>> SubmitForApprovalAsync(string userId, int itemId, CancellationToken ct = default) =>
        ChangeStatusAsync(userId, itemId,
            new[] { ProductStatus.Draft, ProductStatus.Rejected },
            ProductStatus.PendingApproval,
            "Submitted for approval.",
            ct,
            async (db, item) =>
            {
                if (string.IsNullOrWhiteSpace(item.ShortDescription))
                    return "Add a short description before submitting.";
                if (!await db.ProductImages.AnyAsync(i => i.ItemId == item.Id, ct))
                    return "Add at least one image before submitting.";
                return null;
            });

    public Task<Result<Item>> DeactivateAsync(string userId, int itemId, CancellationToken ct = default) =>
        ChangeStatusAsync(userId, itemId,
            new[] { ProductStatus.Active }, ProductStatus.Archived,
            "Product deactivated.", ct);

    // Reactivation is reviewed again, so an admin's archive cannot be bypassed.
    public Task<Result<Item>> ReactivateAsync(string userId, int itemId, CancellationToken ct = default) =>
        ChangeStatusAsync(userId, itemId,
            new[] { ProductStatus.Archived }, ProductStatus.PendingApproval,
            "Product resubmitted for approval.", ct);

    // ---- Images ----------------------------------------------------------

    public async Task<Result<Item>> AddImageAsync(
        string userId, int itemId, Stream content, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (item, denied) = await LoadAsync(db, userId, itemId, ct: ct);
        if (item is null)
            return denied!;
        if (item.Status == ProductStatus.Archived)
            return Fail("Reactivate the product before changing its images.");

        return await ChangeImagesAsync(db, userId, item, async () =>
        {
            var result = await _images.SaveAsync(item.Id, content, ct);
            return new Result<Item>(result.Ok, result.Message);
        }, ct);
    }

    public async Task<Result<Item>> DeleteImageAsync(string userId, int imageId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var itemId = await db.ProductImages
            .Where(i => i.Id == imageId)
            .Select(i => (int?)i.ItemId)
            .FirstOrDefaultAsync(ct);

        if (itemId is null)
            return Fail("Image not found.");

        var (item, denied) = await LoadAsync(db, userId, itemId.Value, ct: ct);
        if (item is null)
            return denied!;
        if (item.Status == ProductStatus.Archived)
            return Fail("Reactivate the product before changing its images.");

        return await ChangeImagesAsync(db, userId, item, async () =>
            await _images.DeleteAsync(imageId, ct)
                ? new Result<Item>(true, "Image removed.")
                : Fail("Unable to remove the image."), ct);
    }

    public async Task<Result<Item>> SetPrimaryImageAsync(
        string userId, int itemId, int imageId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (item, denied) = await LoadAsync(db, userId, itemId, ct: ct);
        if (item is null)
            return denied!;
        if (item.Status == ProductStatus.Archived)
            return Fail("Reactivate the product before changing its images.");

        return await ChangeImagesAsync(db, userId, item, async () =>
            await _images.SetPrimaryAsync(item.Id, imageId, ct)
                ? new Result<Item>(true, "Primary image updated.")
                : Fail("Unable to set the primary image."), ct);
    }

    // A shopkeeper changing images on a live product sends it back for review.
    // The status is saved BEFORE the image changes, so a failed save stops the
    // change instead of leaving an Active product with unreviewed images.
    private async Task<Result<Item>> ChangeImagesAsync(
        ApplicationDbContext db, string userId, Item item, Func<Task<Result<Item>>> change, CancellationToken ct)
    {
        var review = item.Status == ProductStatus.Active && await AdminAsync(userId) is null;

        if (review)
        {
            item.Status = ProductStatus.PendingApproval;
            item.RejectionReason = null;
            if (!(await TrySaveAsync(db, item, "", "send the product for re-approval", ct)).Ok)
                return Fail("The product could not be sent for re-approval, so the image was not changed. Please try again.");
        }

        Result<Item> result;
        try
        {
            result = await change();
        }
        catch (OperationCanceledException) when (review)
        {
            // The change never finished, so the live status must come back even though we were cancelled.
            await RestoreActiveAsync(db, item.Id);
            throw;
        }

        // Nothing changed, so give the product its live status back.
        if (!result.Ok && review)
            await RestoreActiveAsync(db, item.Id);

        return result.Ok && review
            ? new Result<Item>(true, result.Message + " The product was sent for re-approval.")
            : result;
    }

    // Deliberately not cancellable: it undoes the re-approval status and must run even after a cancel.
    private static Task<int> RestoreActiveAsync(ApplicationDbContext db, int itemId) =>
        db.Items
            .Where(i => i.Id == itemId && i.Status == ProductStatus.PendingApproval)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, ProductStatus.Active), CancellationToken.None);

    // ---- Admin approval --------------------------------------------------

    public Task<Result<Item>> ApproveAsync(string adminId, int itemId, CancellationToken ct = default) =>
        ReviewAsync(adminId, itemId, ProductStatus.Active, null, ct);

    public Task<Result<Item>> RejectAsync(
        string adminId, int itemId, string reason, CancellationToken ct = default)
    {
        reason = reason?.Trim() ?? "";
        if (reason.Length == 0)
            return Task.FromResult(Fail("A rejection reason is required."));
        if (reason.Length > ProductLimits.RejectionReasonMaxLength)
            return Task.FromResult(Fail(
                $"The reason cannot exceed {ProductLimits.RejectionReasonMaxLength} characters."));

        return ReviewAsync(adminId, itemId, ProductStatus.Rejected, reason, ct);
    }

    private async Task<Result<Item>> ReviewAsync(
        string adminId, int itemId, ProductStatus to, string? reason, CancellationToken ct)
    {
        if (await AdminAsync(adminId) is null)
            return Fail("Only administrators can review products.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var item = await db.Items.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null)
            return Fail("Product not found.");
        if (item.Status != ProductStatus.PendingApproval)
            return Fail("Only products pending approval can be reviewed.");

        item.Status = to;
        item.RejectionReason = reason;
        return await TrySaveAsync(db, item,
            to == ProductStatus.Active ? "Product approved." : "Product rejected.",
            "review the product", ct);
    }

    private async Task<Result<Item>> ChangeStatusAsync(
        string userId, int itemId, ProductStatus[] allowedFrom, ProductStatus to,
        string done, CancellationToken ct, Func<ApplicationDbContext, Item, Task<string?>>? check = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (item, denied) = await LoadAsync(db, userId, itemId, ct: ct);
        if (item is null)
            return denied!;

        if (!allowedFrom.Contains(item.Status))
            return Fail($"A {item.Status} product cannot be moved to {to}.");

        if (check is not null && await check(db, item) is { } problem)
            return Fail(problem);

        item.Status = to;
        item.RejectionReason = null;
        return await TrySaveAsync(db, item, done, "update the product", ct);
    }
}
