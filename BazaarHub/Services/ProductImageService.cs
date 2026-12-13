using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace BazaarHub.Services;

public interface IProductImageService
{
    Task<Result<ProductImage>> SaveAsync(int itemId, Stream content, CancellationToken ct = default);
    Task<bool> DeleteAsync(int imageId, CancellationToken ct = default);
    Task<bool> SetPrimaryAsync(int itemId, int imageId, CancellationToken ct = default);
    void DeleteFiles(IEnumerable<string> relativePaths);
}

/// <summary>
/// Validates, re-encodes and stores product images. It performs no authorization;
/// callers (ProductService) must verify shop ownership first.
/// The database enforces the rules (one primary, unique slot 0..9 per product), so
/// they also hold across several server instances. The in-process lock only avoids
/// pointless conflicts between requests on the same server.
/// </summary>
public sealed class ProductImageService : IProductImageService
{
    public const string RequestPath = "/product-images";

    // One gate per product, kept only while someone holds or waits for it, so the map
    // cannot grow with every product ever touched.
    private sealed class LockEntry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private static readonly Dictionary<int, LockEntry> ItemLocks = new();

    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<ProductImageService> _logger;
    private readonly string _root;

    public ProductImageService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        IConfiguration config,
        IWebHostEnvironment env,
        ILogger<ProductImageService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _root = ResolveRoot(config, env);
    }

    // Shared with Program.cs so storage and serving always use the same folder.
    public static string ResolveRoot(IConfiguration config, IWebHostEnvironment env)
    {
        var configured = config["ProductImages:RootPath"];
        var root = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(env.ContentRootPath, "App_Data", "ProductImages")
            : Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(env.ContentRootPath, configured);
        return Path.GetFullPath(root);
    }

    public static string UrlFor(string relativePath) => $"{RequestPath}/{relativePath}";

    private static async Task<T> WithLockAsync<T>(int itemId, Func<Task<T>> action, CancellationToken ct = default)
    {
        LockEntry entry;
        lock (ItemLocks)
        {
            if (!ItemLocks.TryGetValue(itemId, out entry!))
                ItemLocks[itemId] = entry = new LockEntry();
            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(ct);
            try { return await action(); }
            finally { entry.Gate.Release(); }
        }
        finally
        {
            lock (ItemLocks)
            {
                if (--entry.Users == 0)
                    ItemLocks.Remove(itemId);
            }
        }
    }

    public Task<Result<ProductImage>> SaveAsync(int itemId, Stream content, CancellationToken ct = default) =>
        WithLockAsync(itemId, () => SaveCoreAsync(itemId, content, ct), ct);

    public async Task<bool> DeleteAsync(int imageId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var itemId = await db.ProductImages
            .AsNoTracking()
            .Where(i => i.Id == imageId)
            .Select(i => (int?)i.ItemId)
            .FirstOrDefaultAsync(ct);

        return itemId is not null &&
               await WithLockAsync(itemId.Value, () => DeleteCoreAsync(imageId, ct), ct);
    }

    public Task<bool> SetPrimaryAsync(int itemId, int imageId, CancellationToken ct = default) =>
        WithLockAsync(itemId, () => SetPrimaryCoreAsync(itemId, imageId, ct), ct);

    private async Task<Result<ProductImage>> SaveCoreAsync(int itemId, Stream content, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        if (!await db.Items.AnyAsync(i => i.Id == itemId, ct))
            return new(false, "Product not found.");

        var taken = await db.ProductImages
            .AsNoTracking()
            .Where(i => i.ItemId == itemId)
            .Select(i => new { i.SortOrder, i.IsPrimary })
            .ToListAsync(ct);

        if (taken.Count >= ProductLimits.MaxImagesPerProduct)
            return new(false, $"A product can have at most {ProductLimits.MaxImagesPerProduct} images.");

        // First free slot, so deleting and re-uploading never collides.
        var slot = Enumerable.Range(0, ProductLimits.MaxImagesPerProduct)
            .First(n => taken.All(t => t.SortOrder != n));

        // Hard size cap while reading; the reported length is never trusted.
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > ValidationLimits.MaxImageBytes)
                return new(false, $"Image must be {ValidationLimits.MaxImageBytes / 1024 / 1024} MB or smaller.");
            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
            return new(false, "The image file is empty.");

        // Format and size are read from the file contents, not the name or MIME type.
        buffer.Position = 0;
        IImageInfo info;
        IImageFormat format;
        try
        {
            var identified = await Image.IdentifyWithFormatAsync(buffer, ct);
            info = identified.ImageInfo;
            format = identified.Format;
        }
        catch (Exception ex) when (IsImageError(ex))
        {
            return new(false, "That file is not a valid image.");
        }

        if (format is not (JpegFormat or PngFormat or WebpFormat))
            return new(false, "Only JPEG, PNG and WebP images are allowed.");
        if (info.Width < ValidationLimits.MinImageDimension ||
            info.Height < ValidationLimits.MinImageDimension ||
            info.Width > ValidationLimits.MaxImageDimension ||
            info.Height > ValidationLimits.MaxImageDimension)
            return new(false,
                $"Image must be between {ValidationLimits.MinImageDimension} and " +
                $"{ValidationLimits.MaxImageDimension} pixels on each side.");

        var name = Guid.NewGuid().ToString("N");
        var relMain = $"{itemId}/{name}.webp";
        var relThumb = $"{itemId}/{name}_thumb.webp";
        var absMain = Resolve(relMain);
        var absThumb = Resolve(relThumb);
        int width, height;
        long size;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(absMain)!);
            buffer.Position = 0;

            // Full decode and re-encode drops anything that is not pixel data.
            using var image = await Image.LoadAsync(buffer, ct);
            image.Mutate(x => x.AutoOrient());
            image.Metadata.ExifProfile = null;
            image.Metadata.IccProfile = null;
            image.Metadata.XmpProfile = null;
            image.Metadata.IptcProfile = null;

            if (Math.Max(image.Width, image.Height) > ValidationLimits.ImageMaxSide)
                image.Mutate(x => x.Resize(new ResizeOptions
                {
                    Mode = ResizeMode.Max,
                    Size = new Size(ValidationLimits.ImageMaxSide, ValidationLimits.ImageMaxSide)
                }));

            await image.SaveAsync(absMain, new WebpEncoder { Quality = 85 }, ct);
            width = image.Width;
            height = image.Height;
            size = new FileInfo(absMain).Length;

            using var thumb = image.Clone(x => x.Resize(new ResizeOptions
            {
                Mode = ResizeMode.Max,
                Size = new Size(ValidationLimits.ThumbnailMaxSide, ValidationLimits.ThumbnailMaxSide)
            }));
            await thumb.SaveAsync(absThumb, new WebpEncoder { Quality = 80 }, ct);
        }
        catch (Exception ex) when (IsImageError(ex) || ex is IOException)
        {
            DeleteFiles(new[] { relMain, relThumb });
            _logger.LogWarning(ex, "Image processing failed for item {ItemId}.", itemId);
            return new(false, "The image could not be processed.");
        }
        catch (OperationCanceledException)
        {
            // Cancelled mid-write: remove whatever was already written, then let the cancel pass on.
            DeleteFiles(new[] { relMain, relThumb });
            throw;
        }

        var entity = new ProductImage
        {
            ItemId = itemId,
            FilePath = relMain,
            ThumbnailPath = relThumb,
            ContentType = "image/webp",
            SizeBytes = size,
            Width = width,
            Height = height,
            IsPrimary = !taken.Any(t => t.IsPrimary),
            SortOrder = slot
        };

        db.ProductImages.Add(entity);
        try
        {
            // Not cancellable: the row and its files must either both exist or both be gone.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            // Includes losing a race on another server (unique slot / primary index).
            DeleteFiles(new[] { relMain, relThumb });
            _logger.LogError(ex, "Failed to save image metadata for item {ItemId}.", itemId);
            return new(false, "Unable to save the image. Please try again.");
        }

        return new(true, "Image uploaded.", entity);
    }

    private async Task<bool> DeleteCoreAsync(int imageId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var image = await db.ProductImages.AsNoTracking().FirstOrDefaultAsync(i => i.Id == imageId, ct);
        if (image is null)
            return false;

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            await db.ProductImages.Where(i => i.Id == imageId).ExecuteDeleteAsync(ct);

            // Promote after the delete so two primaries never exist at once.
            if (image.IsPrimary)
            {
                var nextId = await db.ProductImages
                    .Where(i => i.ItemId == image.ItemId)
                    .OrderBy(i => i.SortOrder)
                    .Select(i => (int?)i.Id)
                    .FirstOrDefaultAsync(ct);

                if (nextId is not null)
                    await db.ProductImages.Where(i => i.Id == nextId)
                        .ExecuteUpdateAsync(s => s.SetProperty(i => i.IsPrimary, true), ct);
            }

            // Not cancellable: once the commit starts, files below must match its outcome.
            await tx.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException)
        {
            _logger.LogError(ex, "Failed to delete image {ImageId}.", imageId);
            return false;
        }

        // Files go only after the database change is committed.
        DeleteFiles(new[] { image.FilePath, image.ThumbnailPath });
        return true;
    }

    private async Task<bool> SetPrimaryCoreAsync(int itemId, int imageId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        if (!await db.ProductImages.AnyAsync(i => i.Id == imageId && i.ItemId == itemId, ct))
            return false;

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // Clear first, then set, so the one-primary index is never violated.
            await db.ProductImages
                .Where(i => i.ItemId == itemId && i.IsPrimary && i.Id != imageId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.IsPrimary, false), ct);
            await db.ProductImages
                .Where(i => i.Id == imageId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.IsPrimary, true), ct);

            await tx.CommitAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException)
        {
            _logger.LogError(ex, "Failed to set primary image {ImageId}.", imageId);
            return false;
        }
    }

    private static bool IsImageError(Exception ex) =>
        ex is ImageFormatException ||
        ex is UnknownImageFormatException ||
        ex is InvalidImageContentException ||
        ex is NotSupportedException;

    // Every path is checked to stay inside the image root.
    private string Resolve(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_root, relativePath));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid image path.");
        return full;
    }

    // Best effort. A failure leaves an orphan file and a warning in the log
    // (search for "Could not delete image file") so it can be cleaned up later.
    public void DeleteFiles(IEnumerable<string> relativePaths)
    {
        foreach (var path in relativePaths)
        {
            try
            {
                File.Delete(Resolve(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Could not delete image file {Path}.", path);
            }
        }
    }
}
