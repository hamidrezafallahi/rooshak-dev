namespace OnlineShop.Domain.Entities;

// Durable checkout request and receipt. No new order/cart aggregate.
// All timestamps are UTC Unix seconds, independent of the legacy PostgreSQL DateTime mapping.
public sealed class CheckoutOperation
{
    private CheckoutOperation() { }
    public Guid Id { get; private set; }
    public Guid IdempotencyKey { get; private set; }
    public int CustomerId { get; private set; }
    public string ClientId { get; private set; } = "";
    public string GrantId { get; private set; } = "";
    public string Resource { get; private set; } = "";
    public string RequestHash { get; private set; } = "";
    public string QuoteRevision { get; private set; } = "";
    public string CartRevision { get; private set; } = "";
    public int AddressId { get; private set; }
    public int ShippingMethodId { get; private set; }
    public int PaymentMethodId { get; private set; }
    public int? CouponId { get; private set; }
    public string QuoteJson { get; private set; } = "";
    public string State { get; private set; } = "pending";
    public long CreatedUnix { get; private set; }
    public long ApprovalExpiresUnix { get; private set; }
    public long? DecidedUnix { get; private set; }
    public int? OrderId { get; private set; }
    public long? ReservationExpiresUnix { get; private set; }

    public static CheckoutOperation Create(Guid key, int customerId, string clientId, string grantId, string resource,
        string requestHash, string quoteRevision, string cartRevision, int addressId, int shippingMethodId,
        int paymentMethodId, int? couponId, string quoteJson, long now)
        => new()
        {
            Id = Guid.NewGuid(), IdempotencyKey = key, CustomerId = customerId, ClientId = clientId,
            GrantId = grantId, Resource = resource, RequestHash = requestHash, QuoteRevision = quoteRevision,
            CartRevision = cartRevision, AddressId = addressId, ShippingMethodId = shippingMethodId,
            PaymentMethodId = paymentMethodId, CouponId = couponId, QuoteJson = quoteJson,
            CreatedUnix = now, ApprovalExpiresUnix = now + 300
        };

    public bool CanDecide(long now) => State == "pending" && now < ApprovalExpiresUnix;
    public void Deny(long now)
    {
        if (!CanDecide(now)) throw new InvalidOperationException("Checkout request is not pending.");
        State = "denied";
        DecidedUnix = now;
    }
    public void Complete(int orderId, long now)
    {
        if (!CanDecide(now) || orderId <= 0) throw new InvalidOperationException("Checkout request cannot be completed.");
        State = "committed";
        OrderId = orderId;
        DecidedUnix = now;
        ReservationExpiresUnix = now + 900;
    }
    public void FinishReservation(bool released)
    {
        if (State != "committed" || OrderId == null) throw new InvalidOperationException("No active reservation.");
        State = released ? "reservation_expired" : "reconcile_required";
    }
}
