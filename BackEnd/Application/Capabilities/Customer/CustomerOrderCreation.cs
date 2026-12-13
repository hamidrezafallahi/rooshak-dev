using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;

namespace Application.Capabilities.Customer;

public sealed record OrderCreationResult(string? Error, int? OrderId);

// Shared transaction core, currently reachable ONLY from existing human storefront checkout.
// Do not expose this service as an MCP tool until durable human approval and receipt are implemented.
public sealed class CustomerOrderCreation(CustomerCheckoutHandler checkout, ICustomerCartTransaction transaction,
    ICartRepository carts, ICartItemRepository items, IProductOfferRepository offers,
    IDiscountCodeRepository coupons, IOrderRepository orders)
{
    public Task<OrderCreationResult> CreateFromHumanStorefront(int customerId, int addressId,
        int shippingMethodId, int paymentMethodId, string? coupon, CancellationToken ct)
        => transaction.CreateOrderAsync(token => CreateWithinTransaction(
            new PreviewMyCheckout(customerId, "", addressId, shippingMethodId, paymentMethodId,
                string.IsNullOrWhiteSpace(coupon) ? null : coupon), null, token), ct);

    // Future approved path must compare its persisted expected quote, not use deriveRevision.
    internal async Task<OrderCreationResult> CreateWithinTransaction(PreviewMyCheckout request,
        string? approvedQuoteRevision, CancellationToken ct)
    {
        var actor = request.CustomerId;
        var result = await checkout.QuoteWithinTransaction(request, ct, deriveRevision: approvedQuoteRevision == null);
        if (result.Error != null || result.Quote == null) return new(result.Error ?? "checkout_failed", null);
        var quote = result.Quote;
        if (approvedQuoteRevision != null && !string.Equals(quote.QuoteRevision, approvedQuoteRevision, StringComparison.Ordinal))
            return new("quote_conflict", null);

        var cart = await carts.Query(c => c.UserId == actor && c.IsActive && !c.IsDeleted && c.Status == CartStatus.Active)
            .SingleOrDefaultAsync(ct);
        if (cart == null) return new("cart_invalid", null);
        var rows = await items.Query(i => i.CartId == cart.Id && !i.IsDeleted && i.IsActive)
            .OrderBy(i => i.Id).Take(CustomerCartHandler.MaxLines + 1).ToListAsync(ct);
        if (rows.Count != quote.Items.Count || !rows.Select(i => i.Id).SequenceEqual(quote.Items.Select(i => i.Id)))
            return new("cart_conflict", null);
        var ids = rows.Select(i => i.ProductOfferId).ToArray();
        var stock = await offers.Query(o => ids.Contains(o.Id)).OrderBy(o => o.Id).ToDictionaryAsync(o => o.Id, ct);
        if (stock.Count != rows.Count) return new("offer_unavailable", null);

        var order = Order.Create(actor, quote.ShippingAddressId, quote.ShippingMethodId, quote.PaymentMethodId,
            quote.ShippingCost, quote.ProductDiscount + quote.CouponDiscount, result.CouponId);
        foreach (var row in rows)
        {
            var offer = stock[row.ProductOfferId];
            var expected = quote.Items.Single(i => i.Id == row.Id);
            if (row.Quantity != expected.Quantity || offer.BasePrice != expected.BaseUnitPrice ||
                offer.ProductId != row.ProductId || row.Quantity <= 0 || !offer.CanSell(row.Quantity))
                return new("cart_conflict", null);
            offer.DecreaseInventory(row.Quantity, actor);
            order.AddItem(offer, row.Quantity, actor);
            row.Delete(actor);
        }
        if (order.TotalPrice != quote.MerchandiseSubtotal || order.FinalPrice != quote.FinalPrice)
            return new("quote_conflict", null);
        if (result.CouponId is int couponId)
        {
            var code = await coupons.Query(c => c.Id == couponId && c.IsActive && !c.IsDeleted &&
                (c.UserId == null || c.UserId == actor)).SingleOrDefaultAsync(ct);
            if (code == null || !code.IsValid) return new("coupon_unavailable", null);
            code.Use(actor);
        }
        // Order + stock + soft-deleted cart lines + coupon are committed together.
        cart.MarkCartChanged(actor);
        await orders.AddAsync(order);
        await orders.SaveChangesAsync(ct);
        return new(null, order.Id);
    }
}
