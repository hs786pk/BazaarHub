using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace BazaarHub.Services;

public interface IOrderService
{
    Task<Result<Order>> PlaceAsync(
        string customerId, int itemId, int quantity = 1, int? variantId = null, CancellationToken ct = default);
    Task<List<Order>> GetForCustomerAsync(string customerId, CancellationToken ct = default);
    Task<List<Order>> GetForShopkeeperAsync(string shopkeeperId, CancellationToken ct = default);
    Task<Result<Order>> FulfillAsync(string shopkeeperId, int orderId, CancellationToken ct = default);
    Task<Result<Order>> CancelByShopkeeperAsync(string shopkeeperId, int orderId, CancellationToken ct = default);
    Task<Result<Order>> CancelByCustomerAsync(string customerId, int orderId, CancellationToken ct = default);
}

public class OrderService : IOrderService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ICurrentUserService _currentUser;
    private readonly IShopAccessService _shopAccess;
    private readonly IInventoryService _inventory;
    private readonly TimeProvider _time;
    private readonly ILogger<OrderService> _logger;

    public OrderService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ICurrentUserService currentUser,
        IShopAccessService shopAccess,
        IInventoryService inventory,
        TimeProvider time,
        ILogger<OrderService> logger)
    {
        _dbFactory = dbFactory;
        _currentUser = currentUser;
        _shopAccess = shopAccess;
        _inventory = inventory;
        _time = time;
        _logger = logger;
    }

    public async Task<Result<Order>> PlaceAsync(
        string customerId,
        int itemId,
        int quantity = 1,
        int? variantId = null,
        CancellationToken ct = default)
    {
        try
        {
            var result = await PlaceCoreAsync(customerId, itemId, quantity, variantId, ct);

            if (result.Ok)
                _logger.LogInformation(
                    "Order {OrderId} placed by {CustomerId}: item {ItemId} variant {VariantId} x {Quantity}.",
                    result.Value?.Id, customerId, itemId, variantId, quantity);

            return result;
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            _logger.LogError(ex,
                "Order placement failed for customer {CustomerId}, item {ItemId}.",
                customerId, itemId);
            return new(false, "We could not place your order. Please try again.");
        }
    }

    private async Task<Result<Order>> PlaceCoreAsync(
        string customerId,
        int itemId,
        int quantity,
        int? variantId,
        CancellationToken ct)
    {
        var currentUser = await _currentUser.GetVerifiedInRoleAsync(customerId, AppRoles.Customer, AppRoles.Admin);
        if (currentUser is null)
            return new(false, "You are not authorized to place orders.");

        if (itemId <= 0)
            return new(false, "Invalid product.");

        if (quantity < 1)
            return new(false, "Quantity must be at least 1.");

        if (quantity > ValidationLimits.MaxQuantityPerTransaction)
            return new(false, "Requested quantity exceeds the allowed limit.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var item = await db.Items
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        if (item is null)
            return new(false, "That product no longer exists.");

        if (item.Status != ProductStatus.Active)
            return new(false, "That product is not available.");

        if (item.ShopId <= 0)
            return new(false, "Invalid product shop.");

        ProductVariant? variant = null;
        if (variantId is not null)
        {
            variant = await db.ProductVariants
                .AsNoTracking()
                .FirstOrDefaultAsync(v =>
                    v.Id == variantId && v.ItemId == itemId && v.IsActive, ct);

            if (variant is null)
                return new(false, "That option is not available.");
        }
        else if (await db.ProductVariants.AnyAsync(v => v.ItemId == itemId && v.IsActive, ct))
        {
            return new(false, "Please choose an option.");
        }

        var unitPrice = variant?.Price ?? item.Price;

        var priceCheck = CommerceRules.ValidatePrice(unitPrice, quantity, out var totalPrice);
        if (priceCheck == PriceCheck.InvalidPrice)
            return new(false, "Invalid product price.");
        if (priceCheck == PriceCheck.TotalOverflow)
            return new(false, "The order total is invalid.");

        if (!await _inventory.TryTakeAsync(
                db, itemId, item.ShopId, variant?.Id, quantity, requireActiveProduct: true, ct: ct))
        {
            var left = await _inventory.GetStockAsync(db, itemId, item.ShopId, variant?.Id, ct);

            return new(false, left.HasValue
                ? left.Value <= 0
                    ? $"{item.Name} is out of stock."
                    : $"Only {left.Value} of {item.Name} left."
                : "That product is no longer available.");
        }

        var label = variant is null ? null : CommerceRules.VariantLabel(variant);
        var now = _time.GetUtcNow().UtcDateTime;

        var order = new Order
        {
            CustomerId = currentUser.Id,
            ItemId = item.Id,
            VariantId = variant?.Id,
            VariantLabel = label,
            ShopId = item.ShopId,
            Quantity = quantity,
            UnitPrice = unitPrice,
            TotalPrice = totalPrice,
            OrderedAt = now,
            Status = OrderStatus.Placed
        };

        db.Orders.Add(order);

        db.CustomerInterests.Add(new CustomerInterest
        {
            UserId = currentUser.Id,
            ItemId = item.Id,
            Category = CategoryRules.OrDefault(item.Category),
            Type = InteractionType.Purchase,
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);

        // Not cancellable: once the commit starts, its outcome must not depend on the caller leaving.
        await tx.CommitAsync(CancellationToken.None);

        return new(
            true,
            $"Order placed: {quantity} x {item.Name}{(label is null ? "" : $" ({label})")} = Rs. {order.TotalPrice:N0}.",
            order);
    }

    public async Task<List<Order>> GetForCustomerAsync(string customerId, CancellationToken ct = default)
    {
        var currentUser = await _currentUser.GetVerifiedInRoleAsync(customerId, AppRoles.Customer, AppRoles.Admin);
        if (currentUser is null)
            return new();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Orders
            .AsNoTracking()
            .Where(o => o.CustomerId == currentUser.Id)
            .Include(o => o.Item)
            .Include(o => o.Shop)
            .OrderByDescending(o => o.OrderedAt)
            .Take(ValidationLimits.MaxOrdersPerList)
            .ToListAsync(ct);
    }

    public async Task<List<Order>> GetForShopkeeperAsync(string shopkeeperId, CancellationToken ct = default)
    {
        var currentUser = await _currentUser.GetVerifiedInRoleAsync(shopkeeperId, AppRoles.Shopkeeper);
        if (currentUser is null)
            return new();

        var shopIds = await _shopAccess.GetAssignedShopIdsAsync(currentUser.Id, ct);

        if (shopIds.Count == 0)
            return new();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Orders
            .AsNoTracking()
            .Where(o => shopIds.Contains(o.ShopId))
            .Include(o => o.Item)
            .Include(o => o.Shop)
            .Include(o => o.Customer)
            .OrderByDescending(o => o.OrderedAt)
            .Take(ValidationLimits.MaxOrdersPerList)
            .ToListAsync(ct);
    }

    public Task<Result<Order>> FulfillAsync(string shopkeeperId, int orderId, CancellationToken ct = default) =>
        SetStatusAsync(shopkeeperId, null, orderId, OrderStatus.Fulfilled, ct);

    public Task<Result<Order>> CancelByShopkeeperAsync(string shopkeeperId, int orderId, CancellationToken ct = default) =>
        SetStatusAsync(shopkeeperId, null, orderId, OrderStatus.Cancelled, ct);

    public Task<Result<Order>> CancelByCustomerAsync(string customerId, int orderId, CancellationToken ct = default) =>
        SetStatusAsync(null, customerId, orderId, OrderStatus.Cancelled, ct);

    private async Task<Result<Order>> SetStatusAsync(
        string? shopkeeperId,
        string? customerId,
        int orderId,
        OrderStatus next,
        CancellationToken ct)
    {
        try
        {
            var result = await SetStatusCoreAsync(shopkeeperId, customerId, orderId, next, ct);

            if (result.Ok)
                _logger.LogInformation(
                    "Order {OrderId} set to {Status} by {ActorId}.",
                    orderId, next, shopkeeperId ?? customerId);

            return result;
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            _logger.LogError(ex,
                "Order {OrderId} status change to {Status} failed.",
                orderId, next);
            return new(false, "We could not update the order. Please try again.");
        }
    }

    private async Task<Result<Order>> SetStatusCoreAsync(
        string? shopkeeperId,
        string? customerId,
        int orderId,
        OrderStatus next,
        CancellationToken ct)
    {
        if (orderId <= 0) return new(false, "Invalid order.");

        ApplicationUser? currentUser;

        if (shopkeeperId != null)
        {
            currentUser = await _currentUser.GetVerifiedInRoleAsync(shopkeeperId, AppRoles.Shopkeeper);
            if (currentUser is null)
                return new(false, "You are not authorized to manage orders.");
        }
        else if (customerId != null)
        {
            currentUser = await _currentUser.GetVerifiedInRoleAsync(customerId, AppRoles.Customer, AppRoles.Admin);
            if (currentUser is null)
                return new(false, "You are not authorized to cancel orders.");
        }
        else
        {
            return new(false, "Invalid authorization request.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var order = await db.Orders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order == null)
            return new(false, "Order not found.");
        if (order.Quantity < 1 ||
            order.Quantity > ValidationLimits.MaxQuantityPerTransaction)
        {
            return new(false, "This order has an invalid quantity and cannot be updated.");
        }

        if (customerId != null && order.CustomerId != currentUser.Id)
        {
            _logger.LogWarning(
                "Order status change denied: user {UserId} does not own order {OrderId}.",
                currentUser.Id,
                orderId);
            return new(false, "That order is not yours.");
        }

        if (shopkeeperId != null)
        {
            var allowed = await _shopAccess.IsShopkeeperAssignedAsync(currentUser.Id, order.ShopId, ct);

            if (!allowed)
            {
                _logger.LogWarning(
                    "Order status change denied: shopkeeper {UserId} is not assigned to shop for order {OrderId}.",
                    currentUser.Id,
                    orderId);
                return new(false, "That order is not for your shop.");
            }
        }

        if (order.Status != OrderStatus.Placed)
            return new(false, $"This order is already {order.Status}.");

        var updated = await db.Orders
            .Where(o => o.Id == orderId && o.Status == OrderStatus.Placed)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, next), ct);

        if (updated == 0)
            return new(false, "This order was just updated.");

        if (next == OrderStatus.Cancelled)
        {
            if (!await _inventory.RestoreAsync(db, order.ItemId, order.ShopId, order.VariantId, order.Quantity, ct))
            {
                return new(false, "Unable to restore product stock. The order was not cancelled.");
            }
        }

        // Not cancellable: status change and stock restore must commit together or not at all.
        await tx.CommitAsync(CancellationToken.None);

        var verb = next == OrderStatus.Fulfilled ? "fulfilled" : "cancelled";

        return new(
            true,
            $"Order #{order.Id} {verb}. Stock was {(next == OrderStatus.Cancelled ? "restored" : "left as is")}.");
    }
}
