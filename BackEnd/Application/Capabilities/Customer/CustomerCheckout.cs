using Application.Common.Interfaces;
using System.Security.Cryptography;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;

namespace Application.Capabilities.Customer;

public sealed record CheckoutPaymentMethod(int Id, string Title, bool IsOnline);
public sealed record CheckoutPaymentMethods(string? Error, IReadOnlyList<CheckoutPaymentMethod> Items, int? NextAfterId);
public sealed record CheckoutQuote(string QuoteRevision, string CartRevision, int ShippingAddressId, int ShippingMethodId,
    string ShippingMethodTitle, int PaymentMethodId, string PaymentMethodTitle, bool IsOnline,
    IReadOnlyList<CartLine> Items, decimal MerchandiseSubtotal, decimal ProductDiscount, decimal CouponDiscount,
    decimal ShippingCost, decimal FinalPrice, string PriceUnit, bool RequiresCustomerConfirmation);
public sealed record CheckoutQuoteResult(string? Error, CheckoutQuote? Quote)
{
    internal int? CouponId { get; init; }
}
public sealed record PreviewMyCheckout(int CustomerId, string ExpectedCartRevision, int ShippingAddressId,
    int ShippingMethodId, int PaymentMethodId, string? Coupon = null) : IRequest<CheckoutQuoteResult>;
public sealed record ListCheckoutPaymentMethods(int CustomerId, int AfterId = 0, int Limit = 20) : IRequest<CheckoutPaymentMethods>;

// Read-only quote; its digest is a stale-state detector, NOT an approval, bearer credential or order authorization.
public sealed class CustomerCheckoutHandler(CustomerCartHandler cart, ICustomerCartTransaction transaction,
    IUserRepository users, IUserAddressRepository addresses, IShippingMethodRepository shipping,
    IPaymentMethodRepository payments, PaymentProviderResolver providerResolver) :
    IRequestHandler<PreviewMyCheckout, CheckoutQuoteResult>, IRequestHandler<ListCheckoutPaymentMethods, CheckoutPaymentMethods>
{
    private static CheckoutQuoteResult Fail(string error) => new(error, null);
    private Task<bool> Active(int id, CancellationToken ct) =>
        users.Query(u => u.Id == id && u.RoleId == 6 && u.IsActive && !u.IsDeleted).AnyAsync(ct);
    private IQueryable<PaymentMethod> AvailablePayments(bool managed)
    {
        var available = providerResolver.AvailableMethodCodes(PaymentEnvironment.Live, managed);
        return payments.Query(p => !p.IsDeleted && p.IsActive && p.IsOnline && available.Contains(p.Code)).AsNoTracking();
    }

    public Task<CheckoutPaymentMethods> Handle(ListCheckoutPaymentMethods r, CancellationToken ct)
    {
        if (r.AfterId < 0 || r.Limit is < 1 or > 20)
            return Task.FromResult(new CheckoutPaymentMethods("invalid_request", [], null));
        return transaction.ReadAsync<CheckoutPaymentMethods>(async token =>
        {
            if (r.CustomerId <= 0 || !await Active(r.CustomerId, token)) return new("forbidden", [], null);
            var rows = await AvailablePayments(true).Where(p => p.Id > r.AfterId).OrderBy(p => p.Id)
                .Select(p => new CheckoutPaymentMethod(p.Id, p.Title, p.IsOnline)).Take(r.Limit + 1).ToListAsync(token);
            var more = rows.Count > r.Limit;
            if (more) rows.RemoveAt(r.Limit);
            return new(null, rows, more ? rows[^1].Id : null);
        }, error => new(error, [], null), ct);
    }

    public Task<CheckoutQuoteResult> Handle(PreviewMyCheckout r, CancellationToken ct)
    {
        if (!CustomerCartHandler.ValidRevision(r.ExpectedCartRevision) || r.ShippingAddressId <= 0 ||
            r.ShippingMethodId <= 0 || r.PaymentMethodId <= 0)
            return Task.FromResult(Fail("invalid_request"));
        return transaction.ReadAsync<CheckoutQuoteResult>(token => QuoteWithinTransaction(r, token), Fail, ct);
    }

    // Only a transaction owner may call this; legacy human checkout can derive current revision in the same snapshot.
    internal async Task<CheckoutQuoteResult> QuoteWithinTransaction(PreviewMyCheckout r, CancellationToken token, bool deriveRevision = false)
    {
            if (r.ShippingAddressId <= 0 || r.ShippingMethodId <= 0 || r.PaymentMethodId <= 0 ||
                (!deriveRevision && !CustomerCartHandler.ValidRevision(r.ExpectedCartRevision))) return Fail("invalid_request");
            var current = await cart.ReadWithinTransaction(new(r.CustomerId, r.Coupon), token);
            if (current.Error != null) return Fail(current.Error);
            var view = current.Cart!;
            if (!deriveRevision && !string.Equals(view.Revision, r.ExpectedCartRevision, StringComparison.Ordinal)) return Fail("cart_conflict");
            if (!view.Valid) return Fail("cart_invalid");
            if (r.Coupon != null && current.CouponValid != true) return Fail("coupon_unavailable");

            // Owned, active address only. The address itself is not returned in this tool.
            var address = await addresses.Query(a => a.Id == r.ShippingAddressId && a.UserId == r.CustomerId &&
                a.IsActive && !a.IsDeleted).AsNoTracking()
                .Select(a => new { a.Id, a.Name, a.PhoneNumber, a.City, a.State, a.PostalCode, a.FullAddress, a.UpdatedAt })
                .SingleOrDefaultAsync(token);
            if (address == null) return Fail("address_unavailable");
            // Existing storefront uses a configured flat price; IsDefault selects a default method, not a zone.
            var method = await shipping.Query(s => s.Id == r.ShippingMethodId && s.IsActive && !s.IsDeleted && s.Price >= 0)
                .AsNoTracking().Select(s => new { s.Id, s.Title, s.Price, s.EstimatedDeliveryTime, s.UpdatedAt }).SingleOrDefaultAsync(token);
            if (method == null) return Fail("shipping_unavailable");
            var payment = await AvailablePayments(!deriveRevision).Where(p => p.Id == r.PaymentMethodId)
                .Select(p => new { p.Id, p.Title, p.IsOnline, p.Code, p.UpdatedAt }).SingleOrDefaultAsync(token);
            if (payment == null) return Fail("payment_unavailable");

            // Match order money columns (decimal(18,2)); rounding occurs at aggregate discount boundary.
            // No gateway unit conversion here: the payment phase must validate its own exact currency contract.
            static decimal Money(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
            var subtotal = Money(view.MerchandiseSubtotal);
            var productDiscount = Math.Clamp(Money(view.ProductDiscount), 0m, subtotal);
            var couponDiscount = Math.Clamp(Money(current.CouponDiscount ?? 0m), 0m, subtotal - productDiscount);
            var shippingCost = Money(method.Price);
            var final = subtotal - productDiscount - couponDiscount + shippingCost;
            const decimal maxStoredAmount = 9999999999999999.99m;
            if (subtotal > maxStoredAmount || final > maxStoredAmount) return Fail("amount_out_of_range");

            var binding = providerResolver.ResolveForNew(payment.Code, PaymentEnvironment.Live, final, !deriveRevision);
            if (binding == null) return Fail("payment_unavailable");

            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = "rooshak-checkout-quote-v1", actor = r.CustomerId, cart = view.Revision,
                address, shipping = method, payment, provider = binding.Configuration.Identity, couponId = current.CouponId,
                subtotal, productDiscount, couponDiscount, shippingCost, final, currency = "toman"
            }))).ToLowerInvariant();
            return new CheckoutQuoteResult(null, new(digest, view.Revision, address.Id, method.Id, method.Title, payment.Id,
                payment.Title, payment.IsOnline, view.Items, subtotal, productDiscount, couponDiscount, shippingCost, final,
                "toman", true)) { CouponId = current.CouponId };
    }
}
