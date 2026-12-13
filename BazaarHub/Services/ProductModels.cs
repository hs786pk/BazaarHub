using BazaarHub.Models;

namespace BazaarHub.Services;

/// <summary>One page of the storefront. <c>Page</c> is the page actually returned (after clamping).</summary>
public sealed record CatalogPage(List<Item> Items, int Total, int Page);

public sealed class AttributeInput
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class VariantInput
{
    public string SKU { get; set; } = "";
    public string? Size { get; set; }
    public string? Colour { get; set; }
    public string? Model { get; set; }
    public string? Material { get; set; }
    public decimal Price { get; set; }
    public int Stock { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class ProductInput
{
    public string Name { get; set; } = "";
    public string SKU { get; set; } = "";
    public string? Brand { get; set; }
    public string? ShortDescription { get; set; }
    public string? FullDescription { get; set; }
    public string? Category { get; set; }
    public string? Subcategory { get; set; }
    public ProductCondition Condition { get; set; } = ProductCondition.New;
    public decimal Price { get; set; }
    public int Stock { get; set; }
    public int? WeightGrams { get; set; }
    public decimal? LengthCm { get; set; }
    public decimal? WidthCm { get; set; }
    public decimal? HeightCm { get; set; }
    public List<AttributeInput> Attributes { get; set; } = new();
    public List<VariantInput> Variants { get; set; } = new();

    // Full copy of an item (including variants and attributes) so callers that
    // only change a few fields never drop the rest.
    public static ProductInput FromItem(Item item) => new()
    {
        Name = item.Name,
        SKU = item.SKU,
        Brand = item.Brand,
        ShortDescription = item.ShortDescription,
        FullDescription = item.FullDescription,
        Category = item.Category,
        Subcategory = item.Subcategory,
        Condition = item.Condition,
        Price = item.Price,
        Stock = item.Stock,
        WeightGrams = item.WeightGrams,
        LengthCm = item.LengthCm,
        WidthCm = item.WidthCm,
        HeightCm = item.HeightCm,
        Attributes = item.Attributes
            .OrderBy(a => a.Name)
            .Select(a => new AttributeInput { Name = a.Name, Value = a.Value })
            .ToList(),
        Variants = item.Variants
            .OrderBy(v => v.SKU)
            .Select(v => new VariantInput
            {
                SKU = v.SKU,
                Size = v.Size,
                Colour = v.Colour,
                Model = v.Model,
                Material = v.Material,
                Price = v.Price,
                Stock = v.Stock,
                IsActive = v.IsActive
            })
            .ToList()
    };
}
