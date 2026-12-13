using System.Security.Cryptography;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;

namespace Application.Capabilities.Customer;

public sealed record CartLine(int Id, int OfferId, int ProductId, string? Name, string? VariantName, string? VariantValue,
    int Quantity, int AvailableQuantity, decimal BaseUnitPrice, decimal UnitPrice, decimal TotalPrice, bool Available);
public sealed record CartView(string Revision, bool Editable, bool Valid, IReadOnlyList<CartLine> Items,
    decimal MerchandiseSubtotal, decimal ProductDiscount, decimal EstimatedMerchandiseTotal, string PriceUnit);
public sealed record CartResult(string? Error, CartView? Cart, bool? CouponValid = null, decimal? CouponDiscount = null, decimal? EstimatedAfterCoupon = null)
{
    // Internal quote binding only; never serialized in the cart tool response.
    internal int? CouponId { get; init; }
}
public sealed record ReadMyCart(int CustomerId, string? Coupon = null) : IRequest<CartResult>;
public enum CartChange { Add, SetQuantity, Remove }
public sealed record ChangeMyCart(int CustomerId, string ExpectedRevision, CartChange Change, int TargetId, int Quantity = 0) : IRequest<CartResult>;

// Transaction implementation lives in Infrastructure; no alternate cart persistence.
public interface ICustomerCartTransaction
{
    Task<CartResult> RunAsync(Func<CancellationToken, Task<CartResult>> operation, bool write, CancellationToken ct);
    Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> operation, Func<string, T> failure, CancellationToken ct);
    Task<OrderCreationResult> CreateOrderAsync(Func<CancellationToken, Task<OrderCreationResult>> operation, CancellationToken ct);
    Task<T> WriteAsync<T>(Func<CancellationToken, Task<T>> operation, Func<T, bool> success, Func<string, T> failure, CancellationToken ct);
}

public sealed class CustomerCartHandler(IUserRepository users, ICartRepository carts, ICartItemRepository items,
    IProductOfferRepository offers, IDiscountCodeRepository coupons, ICustomerCartTransaction transaction) :
    IRequestHandler<ReadMyCart, CartResult>, IRequestHandler<ChangeMyCart, CartResult>
{
    public const int MaxLines = 100;
    public const int MaxQuantity = 99;
    private static CartResult Error(string error, CartView? cart = null) => new(error, cart);
    public static bool ValidRevision(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private Task<bool> Active(int id, CancellationToken ct) => users.Query(u => u.Id == id && u.RoleId == 6 && u.IsActive && !u.IsDeleted).AnyAsync(ct);
    private IQueryable<ProductOffers> OfferQuery() => offers.Query().AsNoTracking()
        .Include(o => o.Product).ThenInclude(p => p.Category).ThenInclude(c => c.ParentCategory)
        .Include(o => o.Product).ThenInclude(p => p.Brand)
        .Include(o => o.Supplier).Include(o => o.Discounts).ThenInclude(d => d.Discount);
    private static bool Visible(ProductOffers? o) => o is { IsActive: true, IsDeleted: false, BasePrice: >= 0, Inventory: >= 0 }
        && o.Supplier is { IsActive: true, IsDeleted: false } && o.Product is { IsActive: true, IsDeleted: false }
        && o.Product.Category is { IsActive: true, IsDeleted: false }
        && (o.Product.Category.ParentCategoryId == null || o.Product.Category.ParentCategory is { IsActive: true, IsDeleted: false })
        && (o.Product.BrandId == null || o.Product.Brand is { IsActive: true, IsDeleted: false });
    private sealed record Snapshot(Cart? Entity, List<CartItem> Rows, CartView View);
    private async Task<Snapshot?> Load(int id, CancellationToken ct)
    {
        // Load bounded existing aggregate, including inactive lines so that invalid lines can be removed.
        var cart = await carts.Query(c => c.UserId == id && !c.IsDeleted).SingleOrDefaultAsync(ct);
        var rows = cart == null ? new List<CartItem>() : await items.Query(i => i.CartId == cart.Id && i.Cart.UserId == id && !i.IsDeleted)
            .OrderBy(i => i.Id).Take(MaxLines + 1).ToListAsync(ct);
        if (rows.Count > MaxLines) return null;
        var ids = rows.Select(i => i.ProductOfferId).Distinct().ToArray();
        var catalog = ids.Length == 0 ? new Dictionary<int, ProductOffers>() :
            await OfferQuery().Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id, ct);
        var now = DateTime.UtcNow;
        var lines = rows.Select(i =>
        {
            var offer = catalog.GetValueOrDefault(i.ProductOfferId);
            var visible = Visible(offer) && offer!.ProductId == i.ProductId;
            var available = visible && i.IsActive && i.Quantity is >= 1 and <= MaxQuantity && offer!.Inventory >= i.Quantity;
            var basePrice = visible ? offer!.BasePrice : 0m;
            var price = visible ? offer!.GetFinalPrice(now) : 0m;
            return new CartLine(i.Id, i.ProductOfferId, i.ProductId, visible ? offer!.Product.Name : null,
                visible ? offer!.VariantName : null, visible ? offer!.VariantValue : null, i.Quantity,
                visible ? offer!.Inventory : 0, basePrice, price, price * Math.Max(0, i.Quantity), available);
        }).ToArray();
        var unique = rows.Select(i => i.ProductOfferId).Distinct().Count() == rows.Count;
        var editable = cart == null || (cart.IsActive && cart.Status == CartStatus.Active);
        var valid = editable && unique && lines.Length > 0 && lines.All(l => l.Available);
        // Includes cart/line audit versions and observed live pricing/availability, not wall-clock time.
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            actor = id, cart = cart?.Id, status = cart?.Status, active = cart?.IsActive, updatedAt = cart?.UpdatedAt?.Ticks / 10,
            rows = rows.Select(i => new { i.Id, i.ProductId, i.ProductOfferId, i.Quantity, i.UnitPrice, i.IsActive, updatedAt = i.UpdatedAt?.Ticks / 10 }),
            lines
        }))).ToLowerInvariant();
        var subtotal = lines.Sum(l => l.BaseUnitPrice * Math.Max(0, l.Quantity));
        var total = lines.Sum(l => l.TotalPrice);
        return new(cart, rows, new(revision, editable, valid, lines, subtotal, subtotal - total, total, "toman"));
    }
    public Task<CartResult> Handle(ReadMyCart r, CancellationToken ct) => transaction.RunAsync(token => ReadWithinTransaction(r, token), false, ct);

    // Caller owns the transaction; checkout reads cart, coupon and shipping/payment selections in one snapshot.
    internal async Task<CartResult> ReadWithinTransaction(ReadMyCart r, CancellationToken token)
    {
        if (r.CustomerId <= 0 || !await Active(r.CustomerId, token)) return Error("forbidden");
        var snapshot = await Load(r.CustomerId, token);
        if (snapshot == null) return Error("cart_limit_exceeded");
        if (r.Coupon == null) return new(null, snapshot.View);
        if (r.Coupon.Length is < 1 or > 50 || r.Coupon.Any(char.IsControl) || string.IsNullOrWhiteSpace(r.Coupon))
            return Error("invalid_request");
        var code = r.Coupon.Trim().ToUpperInvariant();
        var now = DateTime.UtcNow;
        // Never disclose whether an unavailable code belongs to another customer.
        var candidates = await coupons.Query(c => c.Code == code && c.IsActive && !c.IsDeleted &&
            (c.UserId == null || c.UserId == r.CustomerId) && c.StartDate <= now && c.EndDate >= now &&
            (c.UsageLimit == null || c.UsedCount < c.UsageLimit) && c.Amount >= 0)
            .AsNoTracking().Take(2).ToListAsync(token);
        if (candidates.Count != 1 || !snapshot.View.Valid) return new(null, snapshot.View, false, 0, null);
        var coupon = candidates[0];
        var total = snapshot.View.EstimatedMerchandiseTotal;
        var discount = Math.Clamp(coupon.IsPercent ? total * Math.Min(coupon.Amount, 100m) / 100m : coupon.Amount, 0m, total);
        return new CartResult(null, snapshot.View, true, discount, total - discount) { CouponId = coupon.Id };
    }

    public Task<CartResult> Handle(ChangeMyCart r, CancellationToken ct)
    {
        if (!ValidRevision(r.ExpectedRevision) || r.TargetId <= 0 ||
            r.Change is not (CartChange.Add or CartChange.SetQuantity or CartChange.Remove) ||
            (r.Change != CartChange.Remove && (r.Quantity is < 1 or > MaxQuantity)) ||
            (r.Change == CartChange.Remove && r.Quantity != 0))
            return Task.FromResult(Error("invalid_request"));
        return transaction.RunAsync(async token =>
        {
            if (r.CustomerId <= 0 || !await Active(r.CustomerId, token)) return Error("forbidden");
            var snapshot = await Load(r.CustomerId, token);
            if (snapshot == null) return Error("cart_limit_exceeded");
            if (!string.Equals(snapshot.View.Revision, r.ExpectedRevision, StringComparison.Ordinal)) return Error("cart_conflict", snapshot.View);
            if (!snapshot.View.Editable) return Error("cart_not_editable", snapshot.View);
            var cart = snapshot.Entity;
            CartItem? line;
            if (r.Change == CartChange.Remove)
            {
                line = snapshot.Rows.SingleOrDefault(i => i.Id == r.TargetId);
                if (line == null || cart == null) return Error("not_found");
                line.Delete(r.CustomerId);
            }
            else
            {
                if (r.Change == CartChange.SetQuantity)
                {
                    line = snapshot.Rows.SingleOrDefault(i => i.Id == r.TargetId);
                    if (line == null || cart == null) return Error("not_found");
                }
                else
                {
                    var existing = snapshot.Rows.Where(i => i.ProductOfferId == r.TargetId).ToArray();
                    if (existing.Length > 1) return Error("cart_invalid", snapshot.View);
                    line = existing.SingleOrDefault();
                }
                var offerId = line?.ProductOfferId ?? r.TargetId;
                var offer = await OfferQuery().SingleOrDefaultAsync(o => o.Id == offerId, token);
                if (!Visible(offer) || (line != null && (!line.IsActive || line.ProductId != offer!.ProductId)))
                    return Error("offer_unavailable", snapshot.View);
                var quantity = r.Change == CartChange.Add ? (long)(line?.Quantity ?? 0) + r.Quantity : r.Quantity;
                if (quantity is < 1 or > MaxQuantity || offer!.Inventory < quantity) return Error("quantity_unavailable", snapshot.View);
                if (line == null && snapshot.Rows.Count >= MaxLines) return Error("cart_limit_exceeded", snapshot.View);
                if (cart == null)
                {
                    cart = Cart.Create(r.CustomerId, [], r.CustomerId);
                    await carts.AddAsync(cart);
                    // Both saves are in the same transaction; never persist an empty cart on a failed operation.
                    await carts.SaveChangesAsync(token);
                }
                if (line == null)
                    await items.AddAsync(CartItem.Create(cart.Id, offer.ProductId, offer.Id, offer.BasePrice, (int)quantity, r.CustomerId));
                else
                    line.SetQuantityAndPrice((int)quantity, offer.BasePrice, r.CustomerId);
            }
            cart!.MarkCartChanged(r.CustomerId);
            await carts.SaveChangesAsync(token);
            var result = await Load(r.CustomerId, token);
            return result == null ? throw new InvalidOperationException("Cart exceeded bounded size after mutation.") : new(null, result.View);
        }, true, ct);
    }
}
