using Api.Security;
using global::Application.Capabilities.Customer;
using MediatR;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace Api.AgentInterface;

public static class CustomerCheckoutTools
{
    private static bool Allowed(CustomerOAuth.Delegation a) =>
        a.Scopes.Contains("customer.checkout.read", StringComparer.Ordinal) &&
        a.Scopes.Contains("customer.cart.read", StringComparer.Ordinal) &&
        a.Scopes.Contains("customer.addresses.read", StringComparer.Ordinal);

    public static async Task AddAuthorizedTools(HttpContext http, McpServerPrimitiveCollection<McpServerTool> tools)
    {
        var actor = await CustomerReadTools.Resolve(http);
        if (actor == null || !Allowed(actor)) return;
        foreach (var name in new[] { nameof(PaymentMethods), nameof(Preview) })
            tools.Add(McpServerTool.Create(typeof(CustomerCheckoutTools).GetMethod(name)!,
                target: null, options: new() { Services = http.RequestServices }));
    }
    private static async Task<CustomerOAuth.Delegation?> Actor(IHttpContextAccessor accessor)
    {
        if (accessor.HttpContext is not { } http) return null;
        var actor = await CustomerReadTools.Resolve(http);
        return actor != null && Allowed(actor) ? actor : null;
    }

    [McpServerTool(Name = "list_checkout_payment_methods", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List active payment method IDs, titles and online status. No payment gateway configuration.")]
    public static async Task<CheckoutPaymentMethods> PaymentMethods(IHttpContextAccessor accessor, ISender sender,
        int afterId = 0, int limit = 20, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor);
        return actor == null ? new("forbidden", [], null) :
            await sender.Send(new ListCheckoutPaymentMethods(actor.CustomerId, afterId, limit), cancellationToken);
    }

    [McpServerTool(Name = "preview_checkout", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Calculate a server-side checkout quote in toman for your cart revision, owned address and active shipping/payment methods. No order, stock reservation, coupon redemption or payment. Quote revision is not approval.")]
    public static async Task<CheckoutQuoteResult> Preview(IHttpContextAccessor accessor, ISender sender, string expectedCartRevision,
        int shippingAddressId, int shippingMethodId, int paymentMethodId, string? coupon = null, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor);
        return actor == null ? new("forbidden", null) :
            await sender.Send(new PreviewMyCheckout(actor.CustomerId, expectedCartRevision, shippingAddressId,
                shippingMethodId, paymentMethodId, coupon), cancellationToken);
    }
}
