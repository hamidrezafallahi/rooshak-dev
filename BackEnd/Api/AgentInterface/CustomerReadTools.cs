using Api.Security;
using global::Application.Capabilities.Customer;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using ModelContextProtocol.Server;
using OpenIddict.Validation.AspNetCore;
using System.ComponentModel;

namespace Api.AgentInterface;

public static class CustomerReadTools
{
    private const string ProfileScope = "customer.profile.read";
    private const string AddressScope = "customer.addresses.read";
    private const string OrderScope = "customer.orders.read";

    public static async Task<CustomerOAuth.Delegation?> Resolve(HttpContext http)
    {
        var authenticated = await http.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        return authenticated.Succeeded && authenticated.Principal != null
            ? await CustomerOAuth.Resolve(http, authenticated.Principal) : null;
    }
    public static async Task AddAuthorizedTools(HttpContext http, McpServerPrimitiveCollection<McpServerTool> tools)
    {
        var actor = await Resolve(http);
        if (actor is null) return;
        foreach (var (method, scope) in new (string Method, string Scope)[]
        {
            (nameof(Profile), ProfileScope),
            (nameof(Addresses), AddressScope), (nameof(Address), AddressScope),
            (nameof(Orders), OrderScope), (nameof(Order), OrderScope), (nameof(OrderStatus), OrderScope)
        })
        {
            if (!actor.Scopes.Contains(scope, StringComparer.Ordinal)) continue;
            tools.Add(McpServerTool.Create(typeof(CustomerReadTools).GetMethod(method)!,
                target: null, options: new() { Services = http.RequestServices }));
        }
    }
    private static async Task<CustomerOAuth.Delegation?> Actor(IHttpContextAccessor accessor, string scope)
    {
        if (accessor.HttpContext is not { } http) return null;
        var actor = await Resolve(http);
        return actor != null && actor.Scopes.Contains(scope, StringComparer.Ordinal) ? actor : null;
    }

    [McpServerTool(Name = "get_my_profile", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the authorized customer's own profile; no account identifier input.")]
    public static async Task<CustomerDetail<CustomerProfile>> Profile(IHttpContextAccessor accessor, ISender sender, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor, ProfileScope);
        return actor is null ? new("forbidden", null) : await sender.Send(new ReadMyProfile(actor.CustomerId), cancellationToken);
    }
    [McpServerTool(Name = "list_my_addresses", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List only your active addresses, paginated by ID.")]
    public static async Task<CustomerPage<AddressSummary>> Addresses(IHttpContextAccessor accessor, ISender sender, int afterId = 0, int limit = 10, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor, AddressScope);
        return actor is null ? new("forbidden", [], null) : await sender.Send(new ListMyAddresses(actor.CustomerId, afterId, limit), cancellationToken);
    }
    [McpServerTool(Name = "get_my_address", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one owned active address. Other accounts' addresses are not found.")]
    public static async Task<CustomerDetail<AddressDetail>> Address(IHttpContextAccessor accessor, ISender sender, int addressId, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor, AddressScope);
        return actor is null ? new("forbidden", null) : await sender.Send(new ReadMyAddress(actor.CustomerId, addressId), cancellationToken);
    }
    [McpServerTool(Name = "list_my_orders", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List only your active historical orders with stored totals in toman; no payment credentials.")]
    public static async Task<CustomerPage<CustomerOrderSummary>> Orders(IHttpContextAccessor accessor, ISender sender, int afterId = 0, int limit = 10, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor, OrderScope);
        return actor is null ? new("forbidden", [], null) : await sender.Send(new ListMyOrders(actor.CustomerId, afterId, limit), cancellationToken);
    }
    [McpServerTool(Name = "get_my_order", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one owned order and a bounded page of its items. Use nextAfterId for the next item page.")]
    public static async Task<CustomerDetail<CustomerOrderDetail>> Order(IHttpContextAccessor accessor, ISender sender, int orderId, int afterItemId = 0, int limit = 10, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor, OrderScope);
        return actor is null ? new("forbidden", null) : await sender.Send(new ReadMyOrder(actor.CustomerId, orderId, afterItemId, limit), cancellationToken);
    }
    [McpServerTool(Name = "get_my_order_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the stored status and tracking code of an owned order.")]
    public static async Task<CustomerDetail<CustomerOrderStatus>> OrderStatus(IHttpContextAccessor accessor, ISender sender, int orderId, CancellationToken cancellationToken = default)
    {
        var actor = await Actor(accessor, OrderScope);
        return actor is null ? new("forbidden", null) : await sender.Send(new ReadMyOrderStatus(actor.CustomerId, orderId), cancellationToken);
    }
}
