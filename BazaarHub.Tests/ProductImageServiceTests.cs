using Microsoft.EntityFrameworkCore;
using BazaarHub.Data;
using BazaarHub.Models;
using BazaarHub.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace BazaarHub.Tests;

public static class TestImages
{
    private static MemoryStream Make(int w, int h, Action<Image<Rgba32>, Stream> save)
    {
        using var img = new Image<Rgba32>(w, h, new Rgba32(180, 40, 40));
        var ms = new MemoryStream();
        save(img, ms);
        ms.Position = 0;
        return ms;
    }

    public static MemoryStream Png(int w = 400, int h = 400) => Make(w, h, (i, s) => i.SaveAsPng(s));
    public static MemoryStream Jpeg(int w = 400, int h = 400) => Make(w, h, (i, s) => i.SaveAsJpeg(s));
    public static MemoryStream Webp(int w = 400, int h = 400) => Make(w, h, (i, s) => i.SaveAsWebp(s));
    public static MemoryStream Gif(int w = 400, int h = 400) => Make(w, h, (i, s) => i.SaveAsGif(s));
    public static MemoryStream Bmp(int w = 400, int h = 400) => Make(w, h, (i, s) => i.SaveAsBmp(s));
}

public sealed class ProductImageServiceTests : IDisposable
{
    private readonly ProductTestKit _kit = new();
    public void Dispose() => _kit.Dispose();

    private async Task<int> NewItemAsync(string shop = "Shop")
    {
        var (_, itemId) = await _kit.Db.AddItemAsync(shop, 1);
        return itemId;
    }

    private Task<List<ProductImage>> RowsAsync(int itemId) => _kit.Db.QueryAsync(c => c.ProductImages
        .AsNoTracking().Where(i => i.ItemId == itemId).OrderBy(i => i.SortOrder).ToListAsync());

    private string[] Files(int itemId)
    {
        var dir = Path.Combine(_kit.ImageRoot, itemId.ToString());
        return Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>();
    }

    private async Task<ImageResult> UploadAsync(int itemId, Stream content)
    {
        using var actor = _kit.As(null);
        return await actor.Images.SaveAsync(itemId, content);
    }

    private async Task<List<ProductImage>> UploadManyAsync(int itemId, int count)
    {
        for (var n = 0; n < count; n++)
            Assert.True((await UploadAsync(itemId, TestImages.Png(300, 300))).Ok);
        return await RowsAsync(itemId);
    }

    // 16
    [Fact]
    public async Task Oversized_uploads_are_rejected()
    {
        var itemId = await NewItemAsync();

        var r = await UploadAsync(itemId, new MemoryStream(new byte[ValidationLimits.MaxImageBytes + 1]));

        Assert.False(r.Ok);
        Assert.Contains("MB", r.Message);
        Assert.Empty(await RowsAsync(itemId));
        Assert.Empty(Files(itemId));
    }

    // 17
    [Theory]
    [InlineData("gif")]
    [InlineData("bmp")]
    [InlineData("text")]
    [InlineData("empty")]
    public async Task Invalid_image_formats_are_rejected(string kind)
    {
        var itemId = await NewItemAsync();
        Stream content = kind switch
        {
            "gif" => TestImages.Gif(),
            "bmp" => TestImages.Bmp(),
            "text" => new MemoryStream("<script>alert(1)</script>"u8.ToArray()),
            _ => new MemoryStream()
        };

        var r = await UploadAsync(itemId, content);

        Assert.False(r.Ok);
        Assert.Empty(await RowsAsync(itemId));
        Assert.Empty(Files(itemId));
    }

    // 17 (the allowed ones)
    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [InlineData("webp")]
    public async Task Jpeg_png_and_webp_are_accepted_and_stored_as_webp(string kind)
    {
        var itemId = await NewItemAsync();
        Stream content = kind switch
        {
            "png" => TestImages.Png(),
            "jpeg" => TestImages.Jpeg(),
            _ => TestImages.Webp()
        };

        var r = await UploadAsync(itemId, content);

        Assert.True(r.Ok, r.Message);
        Assert.Equal("image/webp", r.Image!.ContentType);
        Assert.EndsWith(".webp", r.Image.FilePath);
    }

    // 18
    [Theory]
    [InlineData(299, 400)]
    [InlineData(400, 299)]
    [InlineData(6001, 300)]
    [InlineData(300, 6001)]
    public async Task Images_outside_the_allowed_dimensions_are_rejected(int w, int h)
    {
        var itemId = await NewItemAsync();

        var r = await UploadAsync(itemId, TestImages.Png(w, h));

        Assert.False(r.Ok);
        Assert.Contains("pixels", r.Message);
        Assert.Empty(await RowsAsync(itemId));
        Assert.Empty(Files(itemId));
    }

    // 19
    [Fact]
    public async Task Thumbnail_and_resized_main_image_are_generated()
    {
        var itemId = await NewItemAsync();

        var r = await UploadAsync(itemId, TestImages.Png(2400, 1200));

        Assert.True(r.Ok, r.Message);
        var row = Assert.Single(await RowsAsync(itemId));
        Assert.Equal(ValidationLimits.ImageMaxSide, row.Width);          // 2400 -> 1600
        Assert.Equal(800, row.Height);

        var main = Image.Identify(Path.Combine(_kit.ImageRoot, row.FilePath));
        var thumb = Image.Identify(Path.Combine(_kit.ImageRoot, row.ThumbnailPath));
        Assert.Equal((1600, 800), (main.Width, main.Height));
        Assert.Equal((ValidationLimits.ThumbnailMaxSide, 150), (thumb.Width, thumb.Height));
        Assert.Equal(2, Files(itemId).Length);
        Assert.True(row.SizeBytes > 0);
    }

    // 20
    [Fact]
    public async Task First_image_is_primary_and_primary_can_be_changed()
    {
        var itemId = await NewItemAsync();
        var rows = await UploadManyAsync(itemId, 3);
        Assert.True(rows[0].IsPrimary);
        Assert.Single(rows, r => r.IsPrimary);

        using var actor = _kit.As(null);
        Assert.True(await actor.Images.SetPrimaryAsync(itemId, rows[2].Id));

        var after = await RowsAsync(itemId);
        Assert.Equal(rows[2].Id, Assert.Single(after, r => r.IsPrimary).Id);
    }

    // 20
    [Fact]
    public async Task Primary_cannot_be_set_to_an_image_of_another_product()
    {
        var itemA = await NewItemAsync("A");
        var itemB = await NewItemAsync("B");
        var rowsA = await UploadManyAsync(itemA, 2);
        var rowsB = await UploadManyAsync(itemB, 1);

        using var actor = _kit.As(null);
        Assert.False(await actor.Images.SetPrimaryAsync(itemA, rowsB[0].Id));
        Assert.False(await actor.Images.SetPrimaryAsync(itemA, 999_999));

        Assert.Equal(rowsA[0].Id, Assert.Single(await RowsAsync(itemA), r => r.IsPrimary).Id);
    }

    // 21
    [Fact]
    public async Task Deleting_an_image_removes_row_and_files_and_promotes_another_primary()
    {
        var itemId = await NewItemAsync();
        var rows = await UploadManyAsync(itemId, 2);
        Assert.Equal(4, Files(itemId).Length);

        using var actor = _kit.As(null);
        Assert.True(await actor.Images.DeleteAsync(rows[0].Id));      // the primary

        var left = Assert.Single(await RowsAsync(itemId));
        Assert.Equal(rows[1].Id, left.Id);
        Assert.True(left.IsPrimary);
        Assert.Equal(2, Files(itemId).Length);
        Assert.False(File.Exists(Path.Combine(_kit.ImageRoot, rows[0].FilePath)));
        Assert.False(File.Exists(Path.Combine(_kit.ImageRoot, rows[0].ThumbnailPath)));

        Assert.True(await actor.Images.DeleteAsync(left.Id));
        Assert.Empty(await RowsAsync(itemId));
        Assert.Empty(Files(itemId));
        Assert.False(await actor.Images.DeleteAsync(left.Id));        // already gone
    }

    // 22
    [Fact]
    public async Task A_product_can_have_at_most_ten_images()
    {
        var itemId = await NewItemAsync();
        var rows = await UploadManyAsync(itemId, ProductLimits.MaxImagesPerProduct);
        Assert.Equal(10, rows.Count);

        var extra = await UploadAsync(itemId, TestImages.Png(300, 300));

        Assert.False(extra.Ok);
        Assert.Contains("at most 10", extra.Message);
        Assert.Equal(10, (await RowsAsync(itemId)).Count);
        Assert.Equal(20, Files(itemId).Length);

        using var actor = _kit.As(null);
        Assert.True(await actor.Images.DeleteAsync(rows[3].Id));      // frees a slot
        Assert.True((await UploadAsync(itemId, TestImages.Png(300, 300))).Ok);
    }

    // 23  (regression guard for issue #4 - stays red until the concurrency fix lands)
    [Fact]
    public async Task Simultaneous_uploads_never_exceed_the_limit_and_keep_exactly_one_primary()
    {
        var itemId = await NewItemAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 15).Select(async _ =>
        {
            using var actor = _kit.As(null);
            return await actor.Images.SaveAsync(itemId, TestImages.Png(300, 300));
        }));

        var rows = await RowsAsync(itemId);
        Assert.True(rows.Count <= ProductLimits.MaxImagesPerProduct, $"{rows.Count} images stored.");
        Assert.Equal(results.Count(r => r.Ok), rows.Count);
        Assert.Equal(1, rows.Count(r => r.IsPrimary));
        Assert.Equal(rows.Count * 2, Files(itemId).Length);           // no orphaned files
    }

    // 23  (same: guards the one-primary rule under concurrent changes)
    [Fact]
    public async Task Simultaneous_primary_changes_leave_exactly_one_primary()
    {
        var itemId = await NewItemAsync();
        var rows = await UploadManyAsync(itemId, 5);

        await Task.WhenAll(rows.Select(async row =>
        {
            using var actor = _kit.As(null);
            return await actor.Images.SetPrimaryAsync(itemId, row.Id);
        }));

        Assert.Equal(1, (await RowsAsync(itemId)).Count(r => r.IsPrimary));
    }
}