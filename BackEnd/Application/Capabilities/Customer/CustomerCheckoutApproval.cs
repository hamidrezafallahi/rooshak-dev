using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;

namespace Application.Capabilities.Customer;

// Binding is derived from the validated OAuth grant and server resource, never from tool inputs.
public sealed record CheckoutBinding(int CustomerId, string ClientId, string GrantId, string Resource);
public sealed record PrepareCheckoutRequest(Guid IdempotencyKey, string ExpectedCartRevision, string ExpectedQuoteRevision,
    int ShippingAddressId, int ShippingMethodId, int PaymentMethodId, string? Coupon = null);
public sealed record CheckoutReceipt(Guid OperationId, string State, string QuoteRevision, decimal FinalPrice,
    string PriceUnit, long ApprovalExpiresUnix, int? OrderId, long? ReservationExpiresUnix, string? PaymentState = null);
public sealed record CheckoutOperationResult(string? Error, CheckoutReceipt? Receipt);
public sealed record CheckoutReview(CheckoutReceipt Receipt, string ClientId, CheckoutQuote Quote,
    string? AddressName, string? FullAddress, string? City, string? State, string? PostalCode, string? PhoneNumber);
public sealed record CheckoutReviewResult(string? Error, CheckoutReview? Review);

public sealed class CustomerCheckoutApproval(CustomerCheckoutHandler checkout, CustomerOrderCreation creation,
    ICustomerCartTransaction tx, ICheckoutOperationRepository ledger, IDiscountCodeRepository coupons,
    IUserRepository users, IUserAddressRepository addresses)
{
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static CheckoutOperationResult Fail(string code) => new(code, null);
    private static CheckoutQuote Quote(CheckoutOperation op) =>
        JsonSerializer.Deserialize<CheckoutQuote>(op.QuoteJson) ?? throw new InvalidOperationException("Invalid stored quote.");
    private static CheckoutReceipt Receipt(CheckoutOperation op)
    {
        var quote = Quote(op);
        var state = op.State == "pending" && !op.CanDecide(Now()) ? "approval_expired" : op.State;
        return new(op.Id, state, op.QuoteRevision, quote.FinalPrice, quote.PriceUnit, op.ApprovalExpiresUnix, op.OrderId, op.ReservationExpiresUnix, op.PaymentState);
    }
    private static bool ValidBinding(CheckoutBinding b) => b.CustomerId > 0 &&
        b.ClientId.Length is >= 1 and <= 64 && b.GrantId.Length is >= 1 and <= 100 && b.Resource.Length is >= 1 and <= 500;
    private static bool Matches(CheckoutOperation op, CheckoutBinding b) =>
        op.CustomerId == b.CustomerId && op.ClientId == b.ClientId && op.GrantId == b.GrantId && op.Resource == b.Resource;
    private static string? NormalizeCoupon(string? code) => code == null ? null : code.Trim().ToUpperInvariant();
    private static string Hash(PrepareCheckoutRequest r) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { r.ExpectedCartRevision, r.ExpectedQuoteRevision, r.ShippingAddressId, r.ShippingMethodId, r.PaymentMethodId, Coupon = NormalizeCoupon(r.Coupon) }))).ToLowerInvariant();
    private Task<bool> Active(int id, CancellationToken ct) => users.Query(u => u.Id == id && u.RoleId == 6 && u.IsActive && !u.IsDeleted).AnyAsync(ct);

    public Task<CheckoutOperationResult> Prepare(CheckoutBinding b, PrepareCheckoutRequest r, CancellationToken ct)
    {
        if (!ValidBinding(b) || r.IdempotencyKey == Guid.Empty || !CustomerCartHandler.ValidRevision(r.ExpectedCartRevision) ||
            !CustomerCartHandler.ValidRevision(r.ExpectedQuoteRevision) || r.ShippingAddressId <= 0 ||
            r.ShippingMethodId <= 0 || r.PaymentMethodId <= 0 ||
            (r.Coupon != null && (r.Coupon.Length is < 1 or > 50 || string.IsNullOrWhiteSpace(r.Coupon) || r.Coupon.Any(char.IsControl))))
            return Task.FromResult(Fail("invalid_request"));
        var hash = Hash(r);
        return tx.WriteAsync<CheckoutOperationResult>(async token =>
        {
            if (!await Active(b.CustomerId, token)) return Fail("forbidden");
            var existing = await ledger.Query().SingleOrDefaultAsync(o => o.CustomerId == b.CustomerId &&
                o.ClientId == b.ClientId && o.IdempotencyKey == r.IdempotencyKey, token);
            if (existing != null)
                return Matches(existing, b) && existing.RequestHash == hash ? new(null, Receipt(existing)) : Fail("idempotency_conflict");
            var now = Now();
            if (await ledger.Query().CountAsync(o => o.CustomerId == b.CustomerId && o.State == "pending" &&
                o.ApprovalExpiresUnix > now, token) >= 5) return Fail("pending_limit");
            var current = await checkout.QuoteWithinTransaction(new(b.CustomerId, r.ExpectedCartRevision,
                r.ShippingAddressId, r.ShippingMethodId, r.PaymentMethodId, r.Coupon), token);
            if (current.Error != null || current.Quote == null) return Fail(current.Error ?? "checkout_failed");
            if (current.Quote.QuoteRevision != r.ExpectedQuoteRevision) return Fail("quote_conflict");
            if (current.Quote.FinalPrice <= 0) return Fail("amount_out_of_range");
            var op = CheckoutOperation.Create(r.IdempotencyKey, b.CustomerId, b.ClientId, b.GrantId, b.Resource,
                hash, r.ExpectedQuoteRevision, r.ExpectedCartRevision, r.ShippingAddressId, r.ShippingMethodId,
                r.PaymentMethodId, current.CouponId, JsonSerializer.Serialize(current.Quote), Now());
            await ledger.AddAsync(op, token);
            await ledger.SaveAsync(token);
            return new(null, Receipt(op));
        }, x => x.Error == null, Fail, ct);
    }

    public Task<CheckoutOperationResult> Status(CheckoutBinding b, Guid id, CancellationToken ct) =>
        tx.ReadAsync<CheckoutOperationResult>(async token =>
        {
            if (!ValidBinding(b) || !await Active(b.CustomerId, token)) return Fail("forbidden");
            var op = await ledger.Query().AsNoTracking().SingleOrDefaultAsync(o => o.Id == id &&
                o.CustomerId == b.CustomerId && o.ClientId == b.ClientId && o.GrantId == b.GrantId && o.Resource == b.Resource, token);
            return op == null ? Fail("not_found") : new(null, Receipt(op));
        }, Fail, ct);

    // Reconstruct from persisted selections; the raw coupon code is never stored in the ledger.
    private async Task<PreviewMyCheckout?> Request(CheckoutOperation op, CancellationToken ct)
    {
        string? code = null;
        if (op.CouponId is int couponId)
        {
            code = await coupons.Query(c => c.Id == couponId && c.IsActive && !c.IsDeleted &&
                (c.UserId == null || c.UserId == op.CustomerId)).Select(c => c.Code).SingleOrDefaultAsync(ct);
            if (code == null) return null;
        }
        var request = new PrepareCheckoutRequest(op.IdempotencyKey, op.CartRevision, op.QuoteRevision,
            op.AddressId, op.ShippingMethodId, op.PaymentMethodId, code);
        if (Hash(request) != op.RequestHash) return null;
        return new(op.CustomerId, op.CartRevision, op.AddressId, op.ShippingMethodId, op.PaymentMethodId, code);
    }

    private static CheckoutBinding Binding(CheckoutOperation op) => new(op.CustomerId, op.ClientId, op.GrantId, op.Resource);

    // Human-only API invokes this; the grant checker is supplied by the API identity layer.
    public Task<CheckoutReviewResult> Review(int customerId, Guid id, Func<CheckoutBinding, CancellationToken, Task<bool>> liveGrant, CancellationToken ct) =>
        tx.ReadAsync<CheckoutReviewResult>(async token =>
        {
            if (!await Active(customerId, token)) return new("forbidden", null);
            var op = await ledger.Query().AsNoTracking().SingleOrDefaultAsync(o => o.Id == id && o.CustomerId == customerId, token);
            if (op == null) return new("not_found", null);
            if (!op.CanDecide(Now())) return new(null, new(Receipt(op), op.ClientId, Quote(op), null, null, null, null, null, null));
            if (!await liveGrant(Binding(op), token)) return new("forbidden", null);
            var request = await Request(op, token);
            if (request == null) return new("quote_conflict", null);
            var fresh = await checkout.QuoteWithinTransaction(request, token);
            if (fresh.Error != null || fresh.Quote?.QuoteRevision != op.QuoteRevision) return new("quote_conflict", null);
            var address = await addresses.Query(a => a.Id == op.AddressId && a.UserId == customerId && a.IsActive && !a.IsDeleted)
                .Select(a => new { a.Name, a.FullAddress, a.City, a.State, a.PostalCode, a.PhoneNumber }).SingleOrDefaultAsync(token);
            return address == null ? new("quote_conflict", null) : new(null, new(Receipt(op), op.ClientId, fresh.Quote!,
                address.Name, address.FullAddress, address.City, address.State, address.PostalCode, address.PhoneNumber));
        }, e => new(e, null), ct);

    // This method is not exposed as MCP or as a public MediatR command. The API must verify
    // an independent human session and trusted storefront signature before calling it.
    public Task<CheckoutOperationResult> Decide(int customerId, Guid id, string quoteRevision, bool approve,
        Func<CheckoutBinding, CancellationToken, Task<bool>> liveGrant, CancellationToken ct)
    {
        if (!CustomerCartHandler.ValidRevision(quoteRevision) || id == Guid.Empty) return Task.FromResult(Fail("invalid_request"));
        return tx.WriteAsync<CheckoutOperationResult>(async token =>
        {
            if (!await Active(customerId, token)) return Fail("forbidden");
            var op = await ledger.Query().SingleOrDefaultAsync(o => o.Id == id && o.CustomerId == customerId, token);
            if (op == null) return Fail("not_found");
            if (op.QuoteRevision != quoteRevision) return Fail("quote_conflict");
            // Terminal operation replay is read-only. Conflicting decisions cannot reopen it.
            if (op.State != "pending")
                return (approve && op.OrderId != null) || (!approve && op.State == "denied") ? new(null, Receipt(op)) : Fail("decision_conflict");
            if (!op.CanDecide(Now())) return Fail("approval_expired");
            if (!approve)
            {
                op.Deny(Now());
                await ledger.SaveAsync(token);
                return new(null, Receipt(op));
            }
            if (!await liveGrant(Binding(op), token)) return Fail("forbidden");
            var request = await Request(op, token);
            if (request == null) return Fail("quote_conflict");
            var result = await creation.CreateWithinTransaction(request, op.QuoteRevision, token);
            if (result.Error != null || result.OrderId == null) return Fail(result.Error ?? "checkout_failed");
            // Recheck identity after the order save and before committing the combined shop transaction.
            // Identity is in a separate database; this narrows but cannot eliminate the cross-store revoke race.
            if (!await liveGrant(Binding(op), token)) return Fail("forbidden");
            var now = Now();
            if (!op.CanDecide(now)) return Fail("approval_expired");
            op.Complete(result.OrderId.Value, now);
            await ledger.SaveAsync(token);
            return new(null, Receipt(op));
        }, x => x.Error == null, Fail, ct);
    }
}
