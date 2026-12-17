using Application.Common.Interfaces;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Enums;
using OnlineShop.Domain.Interfaces;
using global::Domain.Enums.Domain.Enums;

namespace Application.Capabilities.Customer;

// Gateway identity and exact amount are server-owned. No provider credentials or result
// are accepted from an MCP client. The adapter/orchestrator must use fresh DI scopes.
public sealed record ManagedGatewayIdentity(string MerchantHash, string MethodCode)
{
    // Null on historic sandbox records; preserve their original merchant hash.
    public PaymentProviderIdentity? ProviderIdentity { get; init; }

    public static ManagedGatewayIdentity CreateBound(PaymentProviderIdentity identity)
    {
        if (identity.ConfigurationId == Guid.Empty || identity.ConfigurationVersion <= 0 ||
            string.IsNullOrWhiteSpace(identity.ProviderCode) || string.IsNullOrWhiteSpace(identity.MerchantIdentity) ||
            string.IsNullOrWhiteSpace(identity.MethodCode) || identity.MethodCode.Length > 50 ||
            !Enum.IsDefined(identity.Environment)) throw new ArgumentException("Invalid provider identity.");
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))).ToLowerInvariant();
        return new(digest, identity.MethodCode) { ProviderIdentity = identity };
    }

    public static ManagedGatewayIdentity Create(string profile, Guid merchant, string methodCode)
    {
        if (profile is not ("sandbox" or "production") || merchant == Guid.Empty ||
            string.IsNullOrWhiteSpace(methodCode) || methodCode.Length > 50) throw new ArgumentException("Invalid gateway identity.");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "rooshak-zarinpal-irr-v1\n" + profile + "\n" + merchant.ToString("D")))).ToLowerInvariant();
        return new(digest, methodCode);
    }
}
public static class ManagedPaymentMoney
{
    // Store amounts are toman. Use an explicit IRR contract, never truncate or round.
    // Conservative Int32 upper bound until the provider's merchant limits are verified.
    public static bool TryRial(decimal toman, out long rial)
    {
        rial = 0;
        if (toman <= 0m || toman > int.MaxValue / 10m) return false;
        var exact = toman * 10m;
        if (decimal.Truncate(exact) != exact) return false;
        rial = (long)exact;
        return true;
    }
}
public sealed record ManagedPaymentReceipt(Guid OperationId, Guid AttemptId, int OrderId, string State,
    decimal AmountToman, long AmountRial, string Currency, long? SettledUnix);
public sealed record ManagedPaymentResult(string? Error, ManagedPaymentReceipt? Receipt, bool Dispatch = false,
    string? Authority = null, string? MerchantHash = null);
public sealed record ManagedPaymentView(Guid OperationId, string QuoteRevision, int OrderId, string OrderState,
    string? PaymentState, decimal AmountToman, long? AmountRial, bool CanStart, bool CanVerify, long? ReservationExpiresUnix,
    Guid? AttemptId);
public sealed record ManagedPaymentViewResult(string? Error, ManagedPaymentView? View);
public sealed record ManagedGatewayRequestResult(string? Authority);
public sealed record ManagedGatewayVerifyResult(string? Reference);

public sealed class ManagedCheckoutPayment(ICustomerCartTransaction tx, ICheckoutOperationRepository ledger,
    IUserRepository users, IOrderRepository orders, IPaymentRepository payments, IPaymentMethodRepository methods)
{
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static ManagedPaymentResult Fail(string code) => new(code, null);
    private static bool ValidIdentity(ManagedGatewayIdentity identity) =>
        CustomerCartHandler.ValidRevision(identity.MerchantHash) && identity.MethodCode.Length is >= 1 and <= 50;
    public static bool ValidAuthority(string? authority) => authority != null &&
        Regex.IsMatch(authority, "\\A[A-Za-z0-9]{36}\\z", RegexOptions.CultureInvariant);
    public static bool ValidReference(string? reference) => reference != null &&
        Regex.IsMatch(reference, "\\A[0-9]{1,20}\\z", RegexOptions.CultureInvariant) && reference.Any(c => c != '0');
    private Task<bool> Active(int actor, CancellationToken ct) =>
        users.Query(u => u.Id == actor && u.RoleId == 6 && u.IsActive && !u.IsDeleted).AnyAsync(ct);
    private Task<CheckoutOperation?> Owned(int actor, Guid id, CancellationToken ct) =>
        ledger.Query().SingleOrDefaultAsync(o => o.Id == id && o.CustomerId == actor, ct);
    private static CheckoutQuote? Quote(CheckoutOperation op) => JsonSerializer.Deserialize<CheckoutQuote>(op.QuoteJson);
    private static ManagedPaymentResult Result(CheckoutOperation op, CheckoutQuote q, bool dispatch = false, string? authority = null)
        => new(null, new(op.Id, op.PaymentAttemptId!.Value, op.OrderId!.Value, op.PaymentState!,
            q.FinalPrice, op.GatewayAmount!.Value, "IRR", op.PaymentSettledUnix), dispatch, authority, op.GatewayMerchantHash);

    private Task<Order?> ExactOrder(CheckoutOperation op, CheckoutQuote q, CancellationToken ct) =>
        ExactOrderCore(op, q, ct);
    private async Task<Order?> ExactOrderCore(CheckoutOperation op, CheckoutQuote q, CancellationToken ct)
    {
        var order = await orders.Query(o => o.Id == op.OrderId && o.UserId == op.CustomerId && o.IsActive && !o.IsDeleted)
            .Include(o => o.Items).Include(o => o.Payments).SingleOrDefaultAsync(ct);
        if (order == null || order.Status != OrderStatus.Pending || order.FinalPrice != q.FinalPrice ||
            order.TotalPrice != q.MerchandiseSubtotal || order.ShippingCost != q.ShippingCost ||
            order.DiscountAmount != q.ProductDiscount + q.CouponDiscount || order.ShippingAddressId != op.AddressId ||
            order.ShippingMethodId != op.ShippingMethodId || order.PaymentMethodId != op.PaymentMethodId ||
            order.DiscountCodeId != op.CouponId || order.Items.Count != q.Items.Count ||
            order.Items.Any(i => i.IsDeleted || !i.IsActive || !q.Items.Any(l => l.OfferId == i.ProductOfferId &&
                l.Quantity == i.Quantity && l.BaseUnitPrice == i.UnitPrice)) ||
            order.Items.Select(i => i.ProductOfferId).Distinct().Count() != order.Items.Count) return null;
        return order;
    }
    private async Task<Payment?> ExactPayment(CheckoutOperation op, CheckoutQuote q, CancellationToken ct)
    {
        if (!ManagedPaymentMoney.TryRial(q.FinalPrice, out var rial) || op.GatewayAmount != rial ||
            op.GatewayCurrency != "IRR") return null;
        return await payments.Query(p => p.Id == op.PaymentId && p.OrderId == op.OrderId && p.IsActive &&
            !p.IsDeleted && p.PaymentMethodId == op.PaymentMethodId && p.Amount == q.FinalPrice &&
            p.Status == PaymentStatus.Pending).SingleOrDefaultAsync(ct);
    }

    // Human view exposes no authority, merchant hash or provider reference.
    public Task<ManagedPaymentViewResult> View(int actor, Guid id, ManagedGatewayIdentity identity, CancellationToken ct) =>
        tx.ReadAsync<ManagedPaymentViewResult>(async token =>
        {
            if (!await Active(actor, token)) return new("forbidden", null);
            var op = await Owned(actor, id, token);
            if (op == null || op.OrderId == null) return new("not_found", null);
            var q = Quote(op);
            if (q == null) return new("checkout_invalid", null);
            var sameMerchant = op.PaymentAttemptId == null || op.GatewayMerchantHash == identity.MerchantHash;
            var canStart = false;
            var canVerify = false;
            if (sameMerchant && op.State == "committed" && op.ReservationExpiresUnix > Now() &&
                q.IsOnline && ManagedPaymentMoney.TryRial(q.FinalPrice, out _) &&
                await methods.Query(m => m.Id == op.PaymentMethodId && m.IsOnline && m.IsActive && !m.IsDeleted &&
                    m.Code == identity.MethodCode).AnyAsync(token))
            {
                var order = await ExactOrder(op, q, token);
                if (order != null)
                {
                    if (op.PaymentAttemptId == null) canStart = order.Payments.Count == 0;
                    else if (op.PaymentState == "awaiting_payment" && ValidAuthority(op.GatewayAuthority))
                    {
                        var payment = await ExactPayment(op, q, token);
                        canStart = payment != null && payment.TransactionId == op.GatewayAuthority &&
                            order.Payments.Count == 1 && order.Payments.Single().Id == payment.Id;
                    }
                }
            }
            if (sameMerchant && op.State is ("committed" or "reconcile_required") &&
                op.PaymentState is ("awaiting_payment" or "unknown") && ValidAuthority(op.GatewayAuthority))
                canVerify = true; // Exact order and payment rechecked by ReadVerification.
            long? amount = ManagedPaymentMoney.TryRial(q.FinalPrice, out var rial) ? rial : null;
            return new(null, new(op.Id, op.QuoteRevision, op.OrderId.Value, op.State, op.PaymentState,
                q.FinalPrice, amount, canStart, canVerify, op.ReservationExpiresUnix, op.PaymentAttemptId));
        }, error => new(error, null), ct);

    // Human start action only. Dispatch=true is issued once, only after the durable
    // transaction commits. Unknown commit -> reconcile, never send a new request.
    public Task<ManagedPaymentResult> Begin(int actor, Guid id, ManagedGatewayIdentity identity, CancellationToken ct, string? expectedRevision = null)
    {
        if (actor <= 0 || id == Guid.Empty || !ValidIdentity(identity)) return Task.FromResult(Fail("invalid_request"));
        return tx.WriteAsync<ManagedPaymentResult>(async token =>
        {
            if (!await Active(actor, token)) return Fail("forbidden");
            var op = await Owned(actor, id, token);
            if (op == null) return Fail("not_found");
            var q = Quote(op);
            if (q == null || op.OrderId == null) return Fail("checkout_invalid");
            if (expectedRevision != null && op.QuoteRevision != expectedRevision) return Fail("quote_conflict");
            if (op.PaymentAttemptId != null)
            {
                if (op.GatewayMerchantHash != identity.MerchantHash) return Fail("gateway_identity_changed");
                // Replay never authorizes another outbound request.
                string? handoff = null;
                if (op.State == "committed" && op.ReservationExpiresUnix > Now() && op.PaymentState == "awaiting_payment" &&
                    ValidAuthority(op.GatewayAuthority) &&
                    await methods.Query(m => m.Id == op.PaymentMethodId && m.IsOnline && m.IsActive && !m.IsDeleted &&
                        m.Code == identity.MethodCode).AnyAsync(token))
                {
                    var existingOrder = await ExactOrder(op, q, token);
                    var existingPayment = await ExactPayment(op, q, token);
                    if (existingOrder != null && existingPayment != null && existingPayment.TransactionId == op.GatewayAuthority &&
                        existingOrder.Payments.Count == 1 && existingOrder.Payments.Single().Id == existingPayment.Id)
                        handoff = op.GatewayAuthority;
                }
                return Result(op, q, authority: handoff);
            }
            if (op.State != "committed" || op.ReservationExpiresUnix == null || op.ReservationExpiresUnix <= Now())
                return Fail("reservation_unavailable");
            if (!q.IsOnline || !ManagedPaymentMoney.TryRial(q.FinalPrice, out var rial)) return Fail("amount_or_method_invalid");
            if (!await methods.Query(m => m.Id == op.PaymentMethodId && m.IsOnline && m.IsActive && !m.IsDeleted &&
                m.Code == identity.MethodCode).AnyAsync(token)) return Fail("payment_method_unavailable");
            var order = await ExactOrder(op, q, token);
            if (order == null || order.Payments.Count != 0) return Fail("reconcile_required");
            var payment = Payment.Create(order.Id, q.FinalPrice, op.PaymentMethodId, actor);
            await payments.AddAsync(payment);
            await payments.SaveChangesAsync(token);
            var now = Now();
            if (op.ReservationExpiresUnix <= now) return Fail("reservation_unavailable");
            op.StartPayment(Guid.NewGuid(), payment.Id, rial, identity.MerchantHash, now);
            await ledger.SaveAsync(token);
            return Result(op, q, dispatch: true);
        }, x => x.Error == null, Fail, ct);
    }

    // Only the trusted provider adapter may supply this result, never browser fields.
    // A timeout or unusable reply is unknown; no automatic second authority request.
    public Task<ManagedPaymentResult> RecordRequest(int actor, Guid id, Guid attempt, ManagedGatewayIdentity identity,
        ManagedGatewayRequestResult answer, CancellationToken ct) =>
        tx.WriteAsync<ManagedPaymentResult>(async token =>
        {
            var op = await Owned(actor, id, token);
            if (op == null || op.PaymentAttemptId != attempt || op.GatewayMerchantHash != identity.MerchantHash)
                return Fail("not_found");
            var q = Quote(op);
            if (q == null) return Fail("checkout_invalid");
            if (op.GatewayAuthority != null)
                return string.Equals(op.GatewayAuthority, answer.Authority, StringComparison.Ordinal) ? Result(op, q) : Fail("authority_conflict");
            if (op.State is not ("committed" or "reconcile_required") || op.PaymentState is not ("starting" or "unknown"))
                return Fail("decision_conflict");
            var payment = await ExactPayment(op, q, token);
            if (payment == null || payment.TransactionId != null) return Fail("reconcile_required");
            if (!ValidAuthority(answer.Authority)) op.MarkPaymentUnknown();
            else
            {
                op.RecordAuthority(answer.Authority!);
                payment.SetTransactionId(answer.Authority!, actor);
            }
            await ledger.SaveAsync(token);
            var handoff = op.State == "committed" && op.ReservationExpiresUnix > Now() &&
                op.PaymentState == "awaiting_payment" ? op.GatewayAuthority : null;
            return Result(op, q, authority: handoff);
        }, x => x.Error == null, Fail, ct);

    // Callback may ask to verify only the exact persisted authority and amount.
    // Callback Status is never evidence of payment. Paid receipt replay needs no provider request.
    public Task<ManagedPaymentResult> ReadVerification(int actor, Guid id, string authority,
        ManagedGatewayIdentity identity, CancellationToken ct) =>
        ReadVerificationCore(actor, id, authority, null, identity, ct);

    // Human callback never supplies a provider authority or amount. Load both from the ledger.
    public Task<ManagedPaymentResult> ReadStoredVerification(int actor, Guid id, string expectedRevision,
        ManagedGatewayIdentity identity, CancellationToken ct) =>
        ReadVerificationCore(actor, id, null, expectedRevision, identity, ct);

    private Task<ManagedPaymentResult> ReadVerificationCore(int actor, Guid id, string? authority, string? expectedRevision,
        ManagedGatewayIdentity identity, CancellationToken ct) =>
        tx.ReadAsync<ManagedPaymentResult>(async token =>
        {
            if (!await Active(actor, token)) return Fail("forbidden");
            var op = await Owned(actor, id, token);
            if (op == null || op.GatewayMerchantHash != identity.MerchantHash) return Fail("not_found");
            if (expectedRevision != null)
            {
                if (op.QuoteRevision != expectedRevision) return Fail("quote_conflict");
                authority = op.GatewayAuthority;
            }
            if (!ValidAuthority(authority) || op.GatewayAuthority != authority) return Fail("not_found");
            var q = Quote(op);
            if (q == null) return Fail("checkout_invalid");
            if (op.PaymentState == "paid") return Result(op, q);
            if (op.State is not ("committed" or "reconcile_required") ||
                op.PaymentState is not ("awaiting_payment" or "unknown")) return Fail("reconcile_required");
            var order = await ExactOrder(op, q, token);
            var payment = await ExactPayment(op, q, token);
            if (order == null || payment == null || payment.TransactionId != authority ||
                order.Payments.Count != 1 || order.Payments.Single().Id != payment.Id) return Fail("reconcile_required");
            return Result(op, q, dispatch: true, authority: authority);
        }, Fail, ct);

    // Only positive provider verification of the persisted amount and authority may
    // settle. Payment, order and receipt update atomically; do not clear a new cart.
    public Task<ManagedPaymentResult> RecordVerification(int actor, Guid id, Guid attempt, string authority,
        ManagedGatewayIdentity identity, ManagedGatewayVerifyResult answer, CancellationToken ct) =>
        tx.WriteAsync<ManagedPaymentResult>(async token =>
        {
            var op = await Owned(actor, id, token);
            if (op == null || op.PaymentAttemptId != attempt || op.GatewayMerchantHash != identity.MerchantHash ||
                !ValidAuthority(authority) || op.GatewayAuthority != authority) return Fail("not_found");
            var q = Quote(op);
            if (q == null) return Fail("checkout_invalid");
            if (op.PaymentState == "paid")
                return ValidReference(answer.Reference) && op.GatewayReference != answer.Reference ? Fail("reference_conflict") : Result(op, q);
            if (op.State is not ("committed" or "reconcile_required") || op.PaymentState is not ("awaiting_payment" or "unknown"))
                return Fail("reconcile_required");
            var order = await ExactOrder(op, q, token);
            var payment = await ExactPayment(op, q, token);
            if (order == null || payment == null || payment.TransactionId != authority ||
                order.Payments.Count != 1 || order.Payments.Single().Id != payment.Id) return Fail("reconcile_required");
            if (!ValidReference(answer.Reference))
            {
                op.MarkPaymentUnknown();
                await ledger.SaveAsync(token);
                return Result(op, q);
            }
            payment.MarkAsPaid(answer.Reference!, actor);
            order.Confirm(actor);
            order.Pay(actor);
            op.SettlePayment(answer.Reference!, Now());
            await ledger.SaveAsync(token);
            return Result(op, q);
        }, x => x.Error == null, Fail, ct);
}
