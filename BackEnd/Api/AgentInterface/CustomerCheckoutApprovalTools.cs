using Api.Security;
using global::Application.Capabilities.Customer;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace Api.AgentInterface;

public static class CustomerCheckoutApprovalTools
{
    private static bool Allowed(HttpContext http, CustomerOAuth.Delegation a) =>
        CustomerCheckoutApprovalEndpoints.Enabled(http.RequestServices.GetRequiredService<IConfiguration>()) &&
        CustomerCheckoutApprovalEndpoints.RequiredScopes.All(s => a.Scopes.Contains(s, StringComparer.Ordinal));
    public static async Task AddAuthorizedTools(HttpContext http, McpServerPrimitiveCollection<McpServerTool> tools)
    {
        var a = await CustomerReadTools.Resolve(http);
        if (a == null || !Allowed(http, a)) return;
        foreach (var name in new[] { nameof(Prepare), nameof(Receipt) })
            tools.Add(McpServerTool.Create(typeof(CustomerCheckoutApprovalTools).GetMethod(name)!,
                target: null, options: new() { Services = http.RequestServices }));
    }
    private static async Task<CheckoutBinding?> Binding(IHttpContextAccessor accessor)
    {
        if (accessor.HttpContext is not { } http) return null;
        var a = await CustomerReadTools.Resolve(http);
        return a == null || !Allowed(http, a) ? null : new(a.CustomerId, a.ClientId, a.GrantId,
            CustomerOAuth.Resource(http.RequestServices.GetRequiredService<IConfiguration>()));
    }
    public sealed record PreparedCheckout(string? Error, CheckoutReceipt? Receipt, string? ApprovalUrl);

    [McpServerTool(Name = "create_checkout_session", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Prepare a durable request, not an order. Reuse the same UUID idempotency key and exact selections on retry. Only the customer may approve via the trusted storefront link.")]
    public static async Task<PreparedCheckout> Prepare(IHttpContextAccessor accessor, CustomerCheckoutApproval service,
        Guid idempotencyKey, string expectedCartRevision, string expectedQuoteRevision, int shippingAddressId,
        int shippingMethodId, int paymentMethodId, string? coupon = null, CancellationToken cancellationToken = default)
    {
        var binding = await Binding(accessor);
        if (binding == null) return new("forbidden", null, null);
        var result = await service.Prepare(binding, new(idempotencyKey, expectedCartRevision, expectedQuoteRevision,
            shippingAddressId, shippingMethodId, paymentMethodId, coupon), cancellationToken);
        var url = result.Receipt?.State == "pending" ? new Uri(CustomerOAuth.ConsentOrigin(
            accessor.HttpContext!.RequestServices.GetRequiredService<IConfiguration>()),
            "/auth/checkout-approval?id=" + result.Receipt.OperationId.ToString("D")).AbsoluteUri : null;
        return new(result.Error, result.Receipt, url);
    }

    [McpServerTool(Name = "get_checkout_receipt", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Reconcile your exact checkout operation and retrieve its durable receipt. Never create a new order to resolve an uncertain outcome.")]
    public static async Task<CheckoutOperationResult> Receipt(IHttpContextAccessor accessor, CustomerCheckoutApproval service,
        Guid operationId, CancellationToken cancellationToken = default)
    {
        var binding = await Binding(accessor);
        return binding == null ? new("forbidden", null) : await service.Status(binding, operationId, cancellationToken);
    }
}
