using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;

namespace BazaarHub.Services;

public interface IProductService
{
    Task<CatalogPage> GetCatalogPageAsync(
        string userId, string? search, string? category, int page, int pageSize, CancellationToken ct = default);
    Task<List<string>> GetCatalogCategoriesAsync(string userId, CancellationToken ct = default);

    /// <summary>Normalized categories already stored on any product. Admin item form only.</summary>
    Task<List<string>> GetCategorySuggestionsAsync(string adminId, CancellationToken ct = default);

    /// <summary>One page of products in the signed-in shopkeeper's shops, newest first.</summary>
    Task<CatalogPage> GetMyProductsAsync(string userId, int page, int pageSize, CancellationToken ct = default);
    Task<List<Item>> GetShopProductsAsync(string adminId, int shopId, CancellationToken ct = default);
    Task<Item?> GetForEditAsync(string userId, int itemId, CancellationToken ct = default);
    Task<Result<Item>> CreateAsync(string userId, int shopId, ProductInput input, CancellationToken ct = default);
    Task<Result<Item>> UpdateAsync(string userId, int itemId, ProductInput input, CancellationToken ct = default);
    Task<Result<Item>> SubmitForApprovalAsync(string userId, int itemId, CancellationToken ct = default);
    Task<Result<Item>> DeactivateAsync(string userId, int itemId, CancellationToken ct = default);
    Task<Result<Item>> ReactivateAsync(string userId, int itemId, CancellationToken ct = default);
    Task<Result<Item>> DeleteAsync(string userId, int itemId, CancellationToken ct = default);
    Task<Result<Item>> AddImageAsync(string userId, int itemId, Stream content, CancellationToken ct = default);
    Task<Result<Item>> DeleteImageAsync(string userId, int imageId, CancellationToken ct = default);
    Task<Result<Item>> SetPrimaryImageAsync(string userId, int itemId, int imageId, CancellationToken ct = default);
    /// <summary>One page of products waiting for approval, oldest first.</summary>
    Task<CatalogPage> GetPendingApprovalAsync(string adminId, int page, int pageSize, CancellationToken ct = default);
    Task<Result<Item>> ApproveAsync(string adminId, int itemId, CancellationToken ct = default);
    Task<Result<Item>> RejectAsync(string adminId, int itemId, string reason, CancellationToken ct = default);
}

/// <summary>
/// The only place pages change products. Identity comes from the authenticated
/// server-side principal; the userId a component passes is only cross-checked.
/// </summary>
public sealed partial class ProductService : IProductService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ICurrentUserService _currentUser;
    private readonly IShopAccessService _shopAccess;
    private readonly IProductImageService _images;
    private readonly TimeProvider _time;
    private readonly ILogger<ProductService> _logger;

    public ProductService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ICurrentUserService currentUser,
        IShopAccessService shopAccess,
        IProductImageService images,
        TimeProvider time,
        ILogger<ProductService> logger)
    {
        _dbFactory = dbFactory;
        _currentUser = currentUser;
        _shopAccess = shopAccess;
        _images = images;
        _time = time;
        _logger = logger;
    }

    // ---- Create / update / delete ---------------------------------------

    public async Task<Result<Item>> CreateAsync(
        string userId, int shopId, ProductInput input, CancellationToken ct = default)
    {
        var user = await _currentUser.GetVerifiedAsync(userId);
        if (user is null)
            return Fail("You must be signed in.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        if (shopId <= 0 ||
            !await db.Shops.AnyAsync(s => s.Id == shopId, ct) ||
            !await CanManageAsync(user, shopId, ct))
        {
            _logger.LogWarning("Product create denied for user {UserId} in shop {ShopId}.", user.Id, shopId);
            return Fail("You cannot add products to that shop.");
        }

        Normalize(input);
        if (Validate(input) is { } error)
            return Fail(error);
        if (await DuplicateAsync(db, shopId, 0, input, ct) is { } duplicate)
            return Fail(duplicate);

        // Every product, including admin-created ones, starts as a draft and goes
        // through the same submission checks (description and image).
        var item = new Item { ShopId = shopId, Status = ProductStatus.Draft };
        Apply(item, input);
        db.Items.Add(item);

        return await TrySaveAsync(db, item, "Product created as a draft.", "create the product", ct);
    }

    public async Task<Result<Item>> UpdateAsync(
        string userId, int itemId, ProductInput input, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (item, denied) = await LoadAsync(db, userId, itemId, includeChildren: true, ct: ct);
        if (item is null)
            return denied!;

        if (item.Status == ProductStatus.Archived)
            return Fail("Reactivate the product before editing it.");

        Normalize(input);
        if (Validate(input) is { } error)
            return Fail(error);
        if (await DuplicateAsync(db, item.ShopId, item.Id, input, ct) is { } duplicate)
            return Fail(duplicate);

        // Variants dropped from the form but with order/sales history are kept inactive.
        await PreserveVariantsWithHistoryAsync(db, item, input, ct);

        // Decided before Apply() so the comparison sees the old values.
        var review = await AdminAsync(userId) is null && NeedsReview(item, input);

        Apply(item, input);

        // A rejected product goes back to draft so it can be fixed and resubmitted.
        if (item.Status == ProductStatus.Rejected)
        {
            item.Status = ProductStatus.Draft;
            item.RejectionReason = null;
        }

        if (review)
            item.Status = ProductStatus.PendingApproval;

        return await TrySaveAsync(db, item,
            review ? "Product saved and sent for re-approval." : "Product saved.",
            "save the product", ct);
    }

    // Price, stock, delivery data and specifications stay freely editable.
    // Anything customers rely on to identify the product needs a new review.
    private static bool NeedsReview(Item item, ProductInput p)
    {
        if (item.Status != ProductStatus.Active)
            return false;

        if (item.Name != p.Name || item.Brand != p.Brand || CategoryRules.Normalize(item.Category) != p.Category ||
            CategoryRules.Normalize(item.Subcategory) != p.Subcategory || item.ShortDescription != p.ShortDescription ||
            item.FullDescription != p.FullDescription || item.Condition != p.Condition)
            return true;

        var before = item.Variants
            .Select(v => (v.SKU.ToUpperInvariant(), v.Size, v.Colour, v.Model, v.Material))
            .ToHashSet();
        var after = p.Variants
            .Select(v => (v.SKU.ToUpperInvariant(), v.Size, v.Colour, v.Model, v.Material))
            .ToHashSet();

        return !before.SetEquals(after);
    }

    // Re-adds (as inactive) any existing variant that the input no longer
    // lists, when that variant has order or sales history, so Apply() keeps
    // it instead of deleting it.
    private async Task PreserveVariantsWithHistoryAsync(
        ApplicationDbContext db, Item item, ProductInput input, CancellationToken ct)
    {
        var removed = item.Variants
            .Where(v => !input.Variants.Any(x => x.SKU.Equals(v.SKU, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (removed.Count == 0)
            return;

        var removedIds = removed.Select(v => v.Id).ToList();

        var idsWithHistory = await db.Orders
            .Where(o => o.VariantId != null && removedIds.Contains(o.VariantId!.Value))
            .Select(o => o.VariantId!.Value)
            .Union(db.Sales
                .Where(s => s.VariantId != null && removedIds.Contains(s.VariantId!.Value))
                .Select(s => s.VariantId!.Value))
            .ToListAsync(ct);

        if (idsWithHistory.Count == 0)
            return;

        var protect = new HashSet<int>(idsWithHistory);

        foreach (var v in removed.Where(v => protect.Contains(v.Id)))
        {
            input.Variants.Add(new VariantInput
            {
                SKU = v.SKU,
                Size = v.Size,
                Colour = v.Colour,
                Model = v.Model,
                Material = v.Material,
                Price = v.Price,
                Stock = v.Stock,
                IsActive = false
            });
        }
    }

    public async Task<Result<Item>> DeleteAsync(string userId, int itemId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (item, denied) = await LoadAsync(db, userId, itemId, ct: ct);
        if (item is null)
            return denied!;

        // Orders and sales keep pointing at the product, so history is never lost.
        if (await db.Orders.AnyAsync(o => o.ItemId == item.Id, ct) ||
            await db.Sales.AnyAsync(s => s.ItemId == item.Id, ct))
        {
            if (item.Status == ProductStatus.Archived)
                return new(true, "This product has order or sales history, so it stays archived.");

            item.Status = ProductStatus.Archived;
            return await TrySaveAsync(db, item,
                "This product has order or sales history, so it was archived instead of deleted.",
                "archive the product", ct);
        }

        var paths = await db.ProductImages
            .Where(i => i.ItemId == item.Id)
            .Select(i => new { i.FilePath, i.ThumbnailPath })
            .ToListAsync(ct);

        // One SaveChanges is one transaction: the product, its variants, attributes
        // and image rows go together (cascade), or not at all.
        // Not cancellable: the database delete and the file cleanup below must not be split.
        db.Items.Remove(item);
        var result = await TrySaveAsync(db, item, "Product deleted.", "delete the product", CancellationToken.None);

        // Files are removed only after the database change is committed.
        if (result.Ok)
            _images.DeleteFiles(paths.SelectMany(p => new[] { p.FilePath, p.ThumbnailPath }));

        return result;
    }

    // ---- Helpers ---------------------------------------------------------

    private static Result<Item> Fail(string message) => new(false, message);

    private Task<ApplicationUser?> AdminAsync(string userId) =>
        _currentUser.GetVerifiedInRoleAsync(userId, AppRoles.Admin);

    private async Task<bool> CanManageAsync(ApplicationUser user, int shopId, CancellationToken ct) =>
        await _currentUser.IsInRoleAsync(user, AppRoles.Admin) ||
        (await _currentUser.IsInRoleAsync(user, AppRoles.Shopkeeper) &&
         await _shopAccess.IsShopkeeperAssignedAsync(user.Id, shopId, ct));

    // Missing and foreign products give the same answer so IDs cannot be probed.
    private async Task<(Item? Item, Result<Item>? Denied)> LoadAsync(
        ApplicationDbContext db, string userId, int itemId, bool includeChildren = false,
        CancellationToken ct = default)
    {
        var user = await _currentUser.GetVerifiedAsync(userId);
        if (user is null)
            return (null, Fail("You must be signed in."));

        IQueryable<Item> query = db.Items;
        if (includeChildren)
            query = query.Include(i => i.Attributes).Include(i => i.Variants);

        var item = itemId > 0 ? await query.FirstOrDefaultAsync(i => i.Id == itemId, ct) : null;
        if (item is null)
            return (null, Fail("Product not found."));

        if (!await CanManageAsync(user, item.ShopId, ct))
        {
            _logger.LogWarning("Product {ItemId} access denied for user {UserId}.", itemId, user.Id);
            return (null, Fail("Product not found."));
        }

        return (item, null);
    }

    private async Task<Result<Item>> TrySaveAsync(
        ApplicationDbContext db, Item item, string ok, string action, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("Product {ItemId}: {Action} succeeded.", item.Id, action);
            return new(true, ok, item);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "Failed to {Action} for product {ItemId}.", action, item.Id);
            return Fail($"Unable to {action}. Check that the title and SKUs are unique, then try again.");
        }
    }

    private async Task<string?> DuplicateAsync(
        ApplicationDbContext db, int shopId, int exceptId, ProductInput p, CancellationToken ct)
    {
        if (await db.Items.AnyAsync(i => i.ShopId == shopId && i.Id != exceptId && i.Name == p.Name, ct))
            return "A product with this title already exists in the shop.";
        if (await db.Items.AnyAsync(i => i.ShopId == shopId && i.Id != exceptId && i.SKU == p.SKU, ct))
            return "This SKU is already used by another product in the shop.";
        return null;
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Trims text and drops completely blank specification/variant rows.
    private static void Normalize(ProductInput p)
    {
        p.Name = p.Name?.Trim() ?? "";
        p.SKU = p.SKU?.Trim() ?? "";
        p.Brand = Clean(p.Brand);
        p.ShortDescription = Clean(p.ShortDescription);
        p.FullDescription = Clean(p.FullDescription);
        p.Category = CategoryRules.Normalize(p.Category);
        p.Subcategory = CategoryRules.Normalize(p.Subcategory);

        p.Attributes = (p.Attributes ?? new())
            .Select(a => new AttributeInput { Name = a.Name?.Trim() ?? "", Value = a.Value?.Trim() ?? "" })
            .Where(a => a.Name.Length > 0 || a.Value.Length > 0)
            .ToList();

        p.Variants = (p.Variants ?? new())
            .Select(v => new VariantInput
            {
                SKU = v.SKU?.Trim() ?? "",
                Size = Clean(v.Size),
                Colour = Clean(v.Colour),
                Model = Clean(v.Model),
                Material = Clean(v.Material),
                Price = v.Price,
                Stock = v.Stock,
                IsActive = v.IsActive
            })
            .Where(v => v.SKU.Length > 0 || v.Size is not null || v.Colour is not null ||
                        v.Model is not null || v.Material is not null)
            .ToList();
    }

    private static bool BadPrice(decimal price) =>
        price < 0 || price > ValidationLimits.MaxPrice || decimal.Round(price, 2) != price;

    private static bool BadDimension(decimal? value) =>
        value is { } v && (v < 0 || v > ProductLimits.MaxDimensionCm || decimal.Round(v, 2) != v);

    private static string? Validate(ProductInput p)
    {
        if (p.Name.Length == 0 || p.Name.Length > ValidationLimits.ItemNameMaxLength)
            return $"Title is required and cannot exceed {ValidationLimits.ItemNameMaxLength} characters.";
        if (p.SKU.Length == 0 || p.SKU.Length > ValidationLimits.SkuMaxLength)
            return $"SKU is required and cannot exceed {ValidationLimits.SkuMaxLength} characters.";
        if (p.Brand is { Length: > ValidationLimits.BrandMaxLength })
            return $"Brand cannot exceed {ValidationLimits.BrandMaxLength} characters.";
        if (p.ShortDescription is { Length: > ValidationLimits.ShortDescriptionMaxLength })
            return $"Short description cannot exceed {ValidationLimits.ShortDescriptionMaxLength} characters.";
        if (p.FullDescription is { Length: > ValidationLimits.FullDescriptionMaxLength })
            return $"Full description cannot exceed {ValidationLimits.FullDescriptionMaxLength} characters.";
        if (p.Category is { Length: > ValidationLimits.CategoryMaxLength } ||
            p.Subcategory is { Length: > ValidationLimits.CategoryMaxLength })
            return $"Category and subcategory cannot exceed {ValidationLimits.CategoryMaxLength} characters.";
        if (!Enum.IsDefined(p.Condition))
            return "Select a valid condition.";
        if (BadPrice(p.Price))
            return $"Price must be between 0 and {ValidationLimits.MaxPrice:N0} with at most 2 decimal places.";
        if (p.Stock < 0 || p.Stock > ValidationLimits.MaxStock)
            return $"Stock must be between 0 and {ValidationLimits.MaxStock:N0}.";
        if (p.WeightGrams is { } w && (w < 0 || w > ProductLimits.MaxWeightGrams))
            return $"Weight must be between 0 and {ProductLimits.MaxWeightGrams:N0} grams.";
        if (BadDimension(p.LengthCm) || BadDimension(p.WidthCm) || BadDimension(p.HeightCm))
            return $"Dimensions must be between 0 and {ProductLimits.MaxDimensionCm:N0} cm with at most 2 decimal places.";

        if (p.Attributes.Count > ValidationLimits.MaxProductAttributes)
            return $"A product can have at most {ValidationLimits.MaxProductAttributes} specifications.";
        foreach (var a in p.Attributes)
        {
            if (a.Name.Length == 0 || a.Value.Length == 0)
                return "Each specification needs both a name and a value.";
            if (a.Name.Length > ProductLimits.AttributeNameMaxLength ||
                a.Value.Length > ProductLimits.AttributeValueMaxLength)
                return "A specification name or value is too long.";
        }
        if (p.Attributes.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return "Specification names must be unique.";

        if (p.Variants.Count > ValidationLimits.MaxProductVariants)
            return $"A product can have at most {ValidationLimits.MaxProductVariants} variants.";
        foreach (var v in p.Variants)
        {
            if (v.SKU.Length == 0 || v.SKU.Length > ValidationLimits.SkuMaxLength)
                return $"Each variant needs a SKU of up to {ValidationLimits.SkuMaxLength} characters.";
            if (v.Size is null && v.Colour is null && v.Model is null && v.Material is null)
                return "Each variant needs at least one of size, colour, model or material.";
            if (new[] { v.Size, v.Colour, v.Model, v.Material }
                .Any(o => o is { Length: > ProductLimits.VariantOptionMaxLength }))
                return $"Variant options cannot exceed {ProductLimits.VariantOptionMaxLength} characters.";
            if (BadPrice(v.Price))
                return "A variant price is invalid (0 or more, at most 2 decimal places).";
            if (v.Stock < 0 || v.Stock > ValidationLimits.MaxStock)
                return $"Variant stock must be between 0 and {ValidationLimits.MaxStock:N0}.";
        }
        if (p.Variants.GroupBy(v => v.SKU, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return "Variant SKUs must be unique within the product.";

        return null;
    }

    // Copies validated input onto the item. Variants are matched by SKU and
    // attributes by name, so existing rows keep their IDs.
    private void Apply(Item item, ProductInput p)
    {
        item.Name = p.Name;
        item.SKU = p.SKU;
        item.Brand = p.Brand;
        item.ShortDescription = p.ShortDescription;
        item.FullDescription = p.FullDescription;
        item.Category = p.Category;
        item.Subcategory = p.Subcategory;
        item.Condition = p.Condition;
        item.Price = p.Price;
        item.Stock = p.Stock;
        item.WeightGrams = p.WeightGrams;
        item.LengthCm = p.LengthCm;
        item.WidthCm = p.WidthCm;
        item.HeightCm = p.HeightCm;
        item.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        foreach (var old in item.Attributes
                     .Where(a => !p.Attributes.Any(x => x.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase)))
                     .ToList())
            item.Attributes.Remove(old);

        foreach (var a in p.Attributes)
        {
            var existing = item.Attributes.FirstOrDefault(
                x => x.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                item.Attributes.Add(new ProductAttribute { Name = a.Name, Value = a.Value });
            else
                existing.Value = a.Value;
        }

        foreach (var old in item.Variants
                     .Where(v => !p.Variants.Any(x => x.SKU.Equals(v.SKU, StringComparison.OrdinalIgnoreCase)))
                     .ToList())
            item.Variants.Remove(old);

        foreach (var v in p.Variants)
        {
            var existing = item.Variants.FirstOrDefault(
                x => x.SKU.Equals(v.SKU, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new ProductVariant { SKU = v.SKU };
                item.Variants.Add(existing);
            }

            existing.Size = v.Size;
            existing.Colour = v.Colour;
            existing.Model = v.Model;
            existing.Material = v.Material;
            existing.Price = v.Price;
            existing.Stock = v.Stock;
            existing.IsActive = v.IsActive;
        }
    }
}
