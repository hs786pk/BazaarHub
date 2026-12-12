using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using BazaarHub.Data;
using BazaarHub.Models;
using BazaarHub.Services;
using Xunit;

namespace BazaarHub.Tests;

// ---- Shared helpers for the product test classes ---------------------------

public sealed class TestEnv : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "tests";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = "";
    public string EnvironmentName { get; set; } = "Testing";
    public string ContentRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

// One caller with its own scope, plus the product services built on that scope.
public sealed class ProductActor : IDisposable
{
    private readonly Actor _actor;
    public ProductService Products { get; }
    public ProductImageService Images { get; }
    public OrderService Orders => _actor.Orders;

    public ProductActor(Actor actor, string imageRoot)
    {
        _actor = actor;
        var sp = actor.Services;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var auth = sp.GetRequiredService<AuthenticationStateProvider>();
        var users = sp.GetRequiredService<UserManager<ApplicationUser>>();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ProductImages:RootPath"] = imageRoot })
            .Build();

        Images = new ProductImageService(
            db, config, new TestEnv { ContentRootPath = imageRoot },
            NullLogger<ProductImageService>.Instance);

        Products = new ProductService(
            db, auth, users, new ShopAccessService(db), Images,
            NullLogger<ProductService>.Instance);
    }

    public void Dispose() => _actor.Dispose();
}

public sealed class ProductTestKit : IDisposable
{
    public TestDb Db { get; } = new();
    public string ImageRoot { get; } =
        Path.Combine(Path.GetTempPath(), $"shop-img-{Guid.NewGuid():N}");

    public ProductActor As(string? userId) => new(Db.As(userId), ImageRoot);

    public async Task<ProductResult> Do(string? userId, Func<ProductService, Task<ProductResult>> action)
    {
        using var actor = As(userId);
        return await action(actor.Products);
    }

    public Task<string> NewUserAsync(string role) =>
        Db.AddUserAsync($"{role.ToLowerInvariant()}-{Guid.NewGuid():N}@test.com", role);

    public Task<int> AddShopAsync(string name) => Db.QueryAsync(async c =>
    {
        var shop = new Shop { Name = name, Location = "Test" };
        c.Shops.Add(shop);
        await c.SaveChangesAsync();
        return shop.Id;
    });

    public async Task<(string KeeperId, int ShopId)> KeeperWithShopAsync(string shopName)
    {
        var shop = await AddShopAsync(shopName);
        var keeper = await NewUserAsync(AppRoles.Shopkeeper);
        await Db.AssignAsync(keeper, shop);
        return (keeper, shop);
    }

    public static ProductInput Input(string name = "Desk Lamp", string sku = "LAMP-1") => new()
    {
        Name = name,
        SKU = sku,
        ShortDescription = "A lamp",
        Category = "Home",
        Price = 100m,
        Stock = 5
    };

    public static VariantInput V(string sku, string? size, decimal price = 10m, int stock = 1) =>
        new() { SKU = sku, Size = size, Price = price, Stock = stock };

    public async Task<int> CreateProductAsync(string keeperId, int shopId, ProductInput? input = null)
    {
        var r = await Do(keeperId, p => p.CreateAsync(keeperId, shopId, input ?? Input()));
        Assert.True(r.Ok, r.Message);
        return r.Item!.Id;
    }

    public Task<Item> ItemAsync(int id) => Db.QueryAsync(c => c.Items
        .AsNoTracking()
        .Include(i => i.Variants)
        .Include(i => i.Attributes)
        .SingleAsync(i => i.Id == id));

    public Task<bool> ItemExistsAsync(int id) => Db.QueryAsync(c => c.Items.AnyAsync(i => i.Id == id));

    public Task<int> ItemCountAsync() => Db.QueryAsync(c => c.Items.CountAsync());

    public Task SetStatusAsync(int itemId, ProductStatus status) => Db.QueryAsync(c => c.Items
        .Where(i => i.Id == itemId)
        .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, status)));

    // Metadata-only image row; enough for rules that just need "has an image".
    public Task<int> AddImageRowAsync(int itemId) => Db.QueryAsync(async c =>
    {
        c.ProductImages.Add(new ProductImage
        {
            ItemId = itemId,
            FilePath = $"{itemId}/seed.webp",
            ThumbnailPath = $"{itemId}/seed_thumb.webp",
            ContentType = "image/webp",
            IsPrimary = true
        });
        await c.SaveChangesAsync();
        return 1;
    });

    public Task<int> AddOrderAsync(string customerId, int itemId, int shopId, int? variantId = null) =>
        Db.QueryAsync(async c =>
        {
            var o = new Order
            {
                CustomerId = customerId,
                ItemId = itemId,
                ShopId = shopId,
                VariantId = variantId,
                Quantity = 1,
                UnitPrice = 10m,
                TotalPrice = 10m
            };
            c.Orders.Add(o);
            await c.SaveChangesAsync();
            return o.Id;
        });

    public Task<int> AddSaleAsync(string keeperId, int itemId, int shopId, int? variantId = null) =>
        Db.QueryAsync(async c =>
        {
            var s = new Sale
            {
                ItemId = itemId,
                ShopId = shopId,
                ShopkeeperId = keeperId,
                VariantId = variantId,
                QuantitySold = 1,
                TotalPrice = 10m
            };
            c.Sales.Add(s);
            await c.SaveChangesAsync();
            return s.Id;
        });

    public void Dispose()
    {
        Db.Dispose();
        try { if (Directory.Exists(ImageRoot)) Directory.Delete(ImageRoot, true); }
        catch (IOException) { /* temp cleanup will remove it */ }
    }
}

// ---- Tests 1-12 -------------------------------------------------------------

public sealed class ProductServiceTests : IDisposable
{
    private readonly ProductTestKit _kit = new();
    public void Dispose() => _kit.Dispose();

    // 1
    [Fact]
    public async Task Create_succeeds_as_draft_with_trimmed_fields()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");

        var r = await _kit.Do(k, p => p.CreateAsync(k, shop, ProductTestKit.Input("  Desk Lamp  ", " LAMP-1 ")));

        Assert.True(r.Ok, r.Message);
        var item = await _kit.ItemAsync(r.Item!.Id);
        Assert.Equal("Desk Lamp", item.Name);
        Assert.Equal("LAMP-1", item.SKU);
        Assert.Equal(ProductStatus.Draft, item.Status);
        Assert.Equal(shop, item.ShopId);
        Assert.Equal(100m, item.Price);
        Assert.Equal(5, item.Stock);
    }

    // 2
    [Fact]
    public async Task Create_rejects_duplicate_name_in_a_shop_but_allows_it_in_another()
    {
        var (k1, shop1) = await _kit.KeeperWithShopAsync("One");
        var (k2, shop2) = await _kit.KeeperWithShopAsync("Two");
        await _kit.CreateProductAsync(k1, shop1, ProductTestKit.Input("Lamp", "A-1"));

        var dup = await _kit.Do(k1, p => p.CreateAsync(k1, shop1, ProductTestKit.Input("Lamp", "A-2")));
        var other = await _kit.Do(k2, p => p.CreateAsync(k2, shop2, ProductTestKit.Input("Lamp", "A-2")));

        Assert.False(dup.Ok);
        Assert.Contains("title already exists", dup.Message);
        Assert.True(other.Ok, other.Message);
    }

    // 3
    [Fact]
    public async Task Create_rejects_duplicate_sku_in_a_shop_but_allows_it_in_another()
    {
        var (k1, shop1) = await _kit.KeeperWithShopAsync("One");
        var (k2, shop2) = await _kit.KeeperWithShopAsync("Two");
        await _kit.CreateProductAsync(k1, shop1, ProductTestKit.Input("Lamp", "SKU-1"));

        var dup = await _kit.Do(k1, p => p.CreateAsync(k1, shop1, ProductTestKit.Input("Lamp 2", "SKU-1")));
        var other = await _kit.Do(k2, p => p.CreateAsync(k2, shop2, ProductTestKit.Input("Lamp 2", "SKU-1")));

        Assert.False(dup.Ok);
        Assert.Contains("SKU is already used", dup.Message);
        Assert.True(other.Ok, other.Message);
    }

    // 4
    [Theory]
    [InlineData(-1.0)]
    [InlineData(100_000_001.0)]
    [InlineData(10.555)]
    public async Task Create_rejects_invalid_prices(double price)
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Price = (decimal)price;

        var r = await _kit.Do(k, p => p.CreateAsync(k, shop, input));

        Assert.False(r.Ok);
        Assert.Equal(0, await _kit.ItemCountAsync());
    }

    // 4
    [Theory]
    [InlineData(-1)]
    [InlineData(1_000_001)]
    public async Task Create_rejects_invalid_stock(int stock)
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Stock = stock;

        var r = await _kit.Do(k, p => p.CreateAsync(k, shop, input));

        Assert.False(r.Ok);
        Assert.Equal(0, await _kit.ItemCountAsync());
    }

    // 5
    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public async Task Create_rejects_invalid_conditions(int condition)
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Condition = (ProductCondition)condition;

        var r = await _kit.Do(k, p => p.CreateAsync(k, shop, input));

        Assert.False(r.Ok);
        Assert.Contains("valid condition", r.Message);
    }

    // 5
    [Fact]
    public async Task Invalid_status_transitions_are_rejected()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var id = await _kit.CreateProductAsync(k, shop);   // Draft

        Assert.False((await _kit.Do(k, p => p.DeactivateAsync(k, id))).Ok);
        Assert.False((await _kit.Do(k, p => p.ReactivateAsync(k, id))).Ok);

        await _kit.SetStatusAsync(id, ProductStatus.Active);
        Assert.False((await _kit.Do(k, p => p.SubmitForApprovalAsync(k, id))).Ok);
        Assert.False((await _kit.Do(k, p => p.ReactivateAsync(k, id))).Ok);

        await _kit.SetStatusAsync(id, ProductStatus.Archived);
        var edit = await _kit.Do(k, p => p.UpdateAsync(k, id, ProductTestKit.Input()));
        Assert.False(edit.Ok);
        Assert.Contains("Reactivate", edit.Message);
    }

    // 6
    [Fact]
    public async Task Attributes_are_created_then_updated_by_name()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Attributes = new()
        {
            new() { Name = "Material", Value = "Cotton" },
            new() { Name = "Fit", Value = "Slim" }
        };
        var id = await _kit.CreateProductAsync(k, shop, input);
        var before = await _kit.ItemAsync(id);
        var materialId = before.Attributes.Single(x => x.Name == "Material").Id;
        Assert.Equal(2, before.Attributes.Count);

        var update = ProductTestKit.Input();
        update.Attributes = new()
        {
            new() { Name = "Material", Value = "Wool" },
            new() { Name = "Colour", Value = "Red" }
        };
        var r = await _kit.Do(k, p => p.UpdateAsync(k, id, update));

        Assert.True(r.Ok, r.Message);
        var after = await _kit.ItemAsync(id);
        Assert.Equal(new[] { "Colour", "Material" }, after.Attributes.Select(x => x.Name).OrderBy(n => n));
        var material = after.Attributes.Single(x => x.Name == "Material");
        Assert.Equal(materialId, material.Id);          // row kept, value changed
        Assert.Equal("Wool", material.Value);
    }

    // 6
    [Fact]
    public async Task Attributes_need_unique_names_and_values()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");

        var dup = ProductTestKit.Input();
        dup.Attributes = new() { new() { Name = "Colour", Value = "Red" }, new() { Name = "colour", Value = "Blue" } };
        var noValue = ProductTestKit.Input();
        noValue.Attributes = new() { new() { Name = "Colour", Value = "" } };

        Assert.False((await _kit.Do(k, p => p.CreateAsync(k, shop, dup))).Ok);
        Assert.False((await _kit.Do(k, p => p.CreateAsync(k, shop, noValue))).Ok);
    }

    // 7
    [Fact]
    public async Task Variants_are_created_then_updated_by_sku()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Variants = new() { ProductTestKit.V("V-S", "S", 10m, 3), ProductTestKit.V("V-M", "M", 12m, 4) };
        var id = await _kit.CreateProductAsync(k, shop, input);
        var smallId = (await _kit.ItemAsync(id)).Variants.Single(v => v.SKU == "V-S").Id;

        var update = ProductTestKit.Input();
        update.Variants = new() { ProductTestKit.V("V-S", "S", 11.5m, 7), ProductTestKit.V("V-L", "L", 15m, 2) };
        var r = await _kit.Do(k, p => p.UpdateAsync(k, id, update));

        Assert.True(r.Ok, r.Message);
        var after = await _kit.ItemAsync(id);
        Assert.Equal(new[] { "V-L", "V-S" }, after.Variants.Select(v => v.SKU).OrderBy(s => s));
        var small = after.Variants.Single(v => v.SKU == "V-S");
        Assert.Equal(smallId, small.Id);
        Assert.Equal(11.5m, small.Price);
        Assert.Equal(7, small.Stock);
        Assert.True(small.IsActive);
    }

    // 8
    [Fact]
    public async Task Duplicate_variant_skus_are_rejected_ignoring_case()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Variants = new() { ProductTestKit.V("X-1", "S"), ProductTestKit.V("x-1", "M") };

        var r = await _kit.Do(k, p => p.CreateAsync(k, shop, input));

        Assert.False(r.Ok);
        Assert.Contains("unique", r.Message);
    }

    // 9
    [Theory]
    [InlineData(true)]    // history is an order
    [InlineData(false)]   // history is a counter sale
    public async Task Variants_with_history_are_kept_inactive_instead_of_deleted(bool viaOrder)
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Variants = new() { ProductTestKit.V("A", "S"), ProductTestKit.V("B", "M") };
        var id = await _kit.CreateProductAsync(k, shop, input);
        var variantA = (await _kit.ItemAsync(id)).Variants.Single(v => v.SKU == "A");

        if (viaOrder)
            await _kit.AddOrderAsync(await _kit.NewUserAsync(AppRoles.Customer), id, shop, variantA.Id);
        else
            await _kit.AddSaleAsync(k, id, shop, variantA.Id);

        var update = ProductTestKit.Input();      // form no longer lists any variant
        var r = await _kit.Do(k, p => p.UpdateAsync(k, id, update));

        Assert.True(r.Ok, r.Message);
        var kept = Assert.Single((await _kit.ItemAsync(id)).Variants);   // B (no history) is gone
        Assert.Equal(variantA.Id, kept.Id);
        Assert.False(kept.IsActive);

        var links = await _kit.Db.QueryAsync(async c =>
            await c.Orders.CountAsync(o => o.VariantId == variantA.Id) +
            await c.Sales.CountAsync(s => s.VariantId == variantA.Id));
        Assert.Equal(1, links);
    }

    // 10
    [Fact]
    public async Task Shopkeepers_cannot_edit_or_create_in_another_shops_products()
    {
        var (k1, shop1) = await _kit.KeeperWithShopAsync("One");
        var (k2, _) = await _kit.KeeperWithShopAsync("Two");
        var id = await _kit.CreateProductAsync(k1, shop1);

        var edit = await _kit.Do(k2, p => p.UpdateAsync(k2, id, ProductTestKit.Input("Hacked", "H-1")));
        var create = await _kit.Do(k2, p => p.CreateAsync(k2, shop1, ProductTestKit.Input("Other", "O-1")));
        using var actor = _kit.As(k2);

        Assert.False(edit.Ok);
        Assert.False(create.Ok);
        Assert.Null(await actor.Products.GetForEditAsync(k2, id));
        Assert.Equal("Desk Lamp", (await _kit.ItemAsync(id)).Name);
        Assert.Equal(1, await _kit.ItemCountAsync());
    }

    // 11
    [Fact]
    public async Task Unauthorized_callers_cannot_delete_a_product()
    {
        var (k1, shop1) = await _kit.KeeperWithShopAsync("One");
        var (k2, _) = await _kit.KeeperWithShopAsync("Two");
        var customer = await _kit.NewUserAsync(AppRoles.Customer);
        var id = await _kit.CreateProductAsync(k1, shop1);

        Assert.False((await _kit.Do(k2, p => p.DeleteAsync(k2, id))).Ok);            // other shop
        Assert.False((await _kit.Do(customer, p => p.DeleteAsync(customer, id))).Ok); // wrong role
        Assert.False((await _kit.Do(null, p => p.DeleteAsync(k1, id))).Ok);          // anonymous
        Assert.False((await _kit.Do(k2, p => p.DeleteAsync(k1, id))).Ok);            // acting as someone else

        Assert.True(await _kit.ItemExistsAsync(id));
    }

    // 12
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Products_with_order_or_sales_history_are_archived_not_deleted(bool viaOrder)
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var id = await _kit.CreateProductAsync(k, shop);
        await _kit.SetStatusAsync(id, ProductStatus.Active);

        if (viaOrder)
            await _kit.AddOrderAsync(await _kit.NewUserAsync(AppRoles.Customer), id, shop);
        else
            await _kit.AddSaleAsync(k, id, shop);

        var first = await _kit.Do(k, p => p.DeleteAsync(k, id));
        var second = await _kit.Do(k, p => p.DeleteAsync(k, id));

        Assert.True(first.Ok, first.Message);
        Assert.Contains("archived", first.Message);
        Assert.True(second.Ok);                                  // stays archived
        Assert.Equal(ProductStatus.Archived, (await _kit.ItemAsync(id)).Status);
    }

    // 12 (the other half: no history means a real delete)
    [Fact]
    public async Task Products_without_history_are_deleted_with_their_variants()
    {
        var (k, shop) = await _kit.KeeperWithShopAsync("Main");
        var input = ProductTestKit.Input();
        input.Variants = new() { ProductTestKit.V("A", "S") };
        var id = await _kit.CreateProductAsync(k, shop, input);

        var r = await _kit.Do(k, p => p.DeleteAsync(k, id));

        Assert.True(r.Ok, r.Message);
        Assert.False(await _kit.ItemExistsAsync(id));
        Assert.Equal(0, await _kit.Db.QueryAsync(c => c.ProductVariants.CountAsync()));
    }
}