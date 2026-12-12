using BazaarHub.Data;
using BazaarHub.Models;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace BazaarHub.Services;

public sealed record OrderResult(bool Ok, string Message, Order? Order = null);

public interface IOrderService
{
    Task<OrderResult> PlaceAsync(string customerId, int itemId, int quantity = 1, int? variantId = null);
    Task<List<Order>> GetForCustomerAsync(string customerId);
    Task<List<Order>> GetForShopkeeperAsync(string shopkeeperId);
    Task<OrderResult> FulfillAsync(string shopkeeperId, int orderId);
    Task<OrderResult> CancelByShopkeeperAsync(string shopkeeperId, int orderId);
    Task<OrderResult> CancelByCustomerAsync(string customerId, int orderId);
}

public class OrderService : IOrderService
{
    private readonly ApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IShopAccessService _shopAccess;
    private readonly IInventoryService _inventory;
    private readonly TimeProvider _time;
    private readonly ILogger<OrderService> _logger;

    public OrderService(
        ApplicationDbContext db,
        ICurrentUserService currentUser,
        IShopAccessService shopAccess,
        IInventoryService inventory,
        TimeProvider time,
        ILogger<OrderService> logger)
    {
        _db = db;
        _currentUser = currentUser;
        _shopAccess = shopAccess;
        _inventory = inventory;
        _time = time;
        _logger = logger;
    }

    public async Task<OrderResult> PlaceAsync(
        string customerId,
        int itemId,
        int quantity = 1,
        int? variantId = null)
    {
        try
        {
            var result = await PlaceCoreAsync(customerId, itemId, quantity, variantId);

            if (result.Ok)
                _logger.LogInformation(
                    "Order {OrderId} placed by {CustomerId}: item {ItemId} variant {VariantId} x {Quantity}.",
                    result.Order?.Id, customerId, itemId, variantId, quantity);

            return result;
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            _db.ChangeTracker.Clear();
            _logger.LogError(ex,
                "Order placement failed for customer {CustomerId}, item {ItemId}.",
                customerId, itemId);
            return new(false, "We could not place your order. Please try again.");
        }
    }

    private async Task<OrderResult> PlaceCoreAsync(
        string customerId,
        int itemId,
        int quantity,
        int? variantId)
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

        await using var tx = await _db.Database.BeginTransactionAsync();

        var item = await _db.Items
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId);

        if (item is null)
            return new(false, "That product no longer exists.");

        // Only approved, active products can be ordered.
        if (item.Status != ProductStatus.Active)
            return new(false, "That product is not available.");

        if (item.ShopId <= 0)
            return new(false, "Invalid product shop.");

        // The variant must belong to this product and be active.
        // Products that have variants cannot be bought without choosing one.
        ProductVariant? variant = null;
        if (variantId is not null)
        {
            variant = await _db.ProductVariants
                .AsNoTracking()
                .FirstOrDefaultAsync(v =>
                    v.Id == variantId && v.ItemId == itemId && v.IsActive);

            if (variant is null)
                return new(false, "That option is not available.");
        }
        else if (await _db.ProductVariants.AnyAsync(v => v.ItemId == itemId && v.IsActive))
        {
            return new(false, "Please choose an option.");
        }

        var unitPrice = variant?.Price ?? item.Price;

        var priceCheck = CommerceRules.ValidatePrice(unitPrice, quantity, out var totalPrice);
        if (priceCheck == PriceCheck.InvalidPrice)
            return new(false, "Invalid product price.");
        if (priceCheck == PriceCheck.TotalOverflow)
            return new(false, "The order total is invalid.");

        // Atomic stock deduction prevents overselling.
        if (!await _inventory.TryTakeAsync(
                itemId, item.ShopId, variant?.Id, quantity, requireActiveProduct: true))
        {
            var left = await _inventory.GetStockAsync(itemId, item.ShopId, variant?.Id);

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

        _db.Orders.Add(order);

        _db.CustomerInterests.Add(new CustomerInterest
        {
            UserId = currentUser.Id,
            ItemId = item.Id,
            Category = CategoryRules.OrDefault(item.Category),
            Type = InteractionType.Purchase,
            CreatedAt = now
        });

        await _db.SaveChangesAsync();
        await tx.CommitAsync();

        return new(
            true,
            $"Order placed: {quantity} x {item.Name}{(label is null ? "" : $" ({label})")} = Rs. {order.TotalPrice:N0}.",
            order);
    }
    public async Task<List<Order>> GetForCustomerAsync(string customerId)
    {
        var currentUser = await _currentUser.GetVerifiedInRoleAsync(customerId, AppRoles.Customer, AppRoles.Admin);
        if (currentUser is null)
            return new();

        return await _db.Orders
            .AsNoTracking()
            .Where(o => o.CustomerId == currentUser.Id)
            .Include(o => o.Item)
            .Include(o => o.Shop)
            .OrderByDescending(o => o.OrderedAt)
            .Take(ValidationLimits.MaxOrdersPerList)
            .ToListAsync();
    }

    public async Task<List<Order>> GetForShopkeeperAsync(string shopkeeperId)
    {
        var currentUser = await _currentUser.GetVerifiedInRoleAsync(shopkeeperId, AppRoles.Shopkeeper);
        if (currentUser is null)
            return new();

        var shopIds = await _shopAccess.GetAssignedShopIdsAsync(currentUser.Id);

        if (shopIds.Count == 0)
            return new();

        return await _db.Orders
            .AsNoTracking()
            .Where(o => shopIds.Contains(o.ShopId))
            .Include(o => o.Item)
            .Include(o => o.Shop)
            .Include(o => o.Customer)
            .OrderByDescending(o => o.OrderedAt)
            .Take(ValidationLimits.MaxOrdersPerList)
            .ToListAsync();
    }

    public async Task<OrderResult> FulfillAsync(
        string shopkeeperId,
        int orderId)
    {
        return await SetStatusAsync(
            shopkeeperId,
            null,
            orderId,
            OrderStatus.Fulfilled);
    }

    public async Task<OrderResult> CancelByShopkeeperAsync(
        string shopkeeperId,
        int orderId)
    {
        return await SetStatusAsync(
            shopkeeperId,
            null,
            orderId,
            OrderStatus.Cancelled);
    }

    public async Task<OrderResult> CancelByCustomerAsync(
        string customerId,
        int orderId)
    {
        return await SetStatusAsync(
            null,
            customerId,
            orderId,
            OrderStatus.Cancelled);
    }

    private async Task<OrderResult> SetStatusAsync(
        string? shopkeeperId,
        string? customerId,
        int orderId,
        OrderStatus next)
    {
        try
        {
            var result = await SetStatusCoreAsync(
                shopkeeperId, customerId, orderId, next);

            if (result.Ok)
                _logger.LogInformation(
                    "Order {OrderId} set to {Status} by {ActorId}.",
                    orderId, next, shopkeeperId ?? customerId);

            return result;
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            _db.ChangeTracker.Clear();
            _logger.LogError(ex,
                "Order {OrderId} status change to {Status} failed.",
                orderId, next);
            return new(false, "We could not update the order. Please try again.");
        }
    }

    private async Task<OrderResult> SetStatusCoreAsync(
        string? shopkeeperId,
        string? customerId,
        int orderId,
        OrderStatus next)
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

        await using var tx = await _db.Database.BeginTransactionAsync();

        var order = await _db.Orders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order == null)
            return new(false, "Order not found.");
        if (order.Quantity < 1 ||
            order.Quantity > ValidationLimits.MaxQuantityPerTransaction)
        {
            return new(
                false,
                "This order has an invalid quantity and cannot be updated.");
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
            var allowed = await _shopAccess.IsShopkeeperAssignedAsync(
                currentUser.Id, order.ShopId);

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

        // Only one caller can change a placed order.
        var updated = await _db.Orders
            .Where(o =>
                o.Id == orderId &&
                o.Status == OrderStatus.Placed)
            .ExecuteUpdateAsync(s =>
                s.SetProperty(o => o.Status, next));

        if (updated == 0)
            return new(false, "This order was just updated.");

        if (next == OrderStatus.Cancelled)
        {
            // Restore stock to the original variant (or product) in its original shop.
            if (!await _inventory.RestoreAsync(
                    order.ItemId, order.ShopId, order.VariantId, order.Quantity))
            {
                // The transaction will roll back the status update too.
                return new(
                    false,
                    "Unable to restore product stock. The order was not cancelled.");
            }
        }

        await tx.CommitAsync();

        var verb = next == OrderStatus.Fulfilled
            ? "fulfilled"
            : "cancelled";

        return new(
            true,
            $"Order #{order.Id} {verb}. Stock was " +
            $"{(next == OrderStatus.Cancelled ? "restored" : "left as is")}.");
    }
}
