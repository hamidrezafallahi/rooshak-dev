using Api.Security;
using global::Application.Capabilities.Customer;
using MediatR;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace Api.AgentInterface;

public static class CustomerCartTools
{
    private const string ReadScope = "customer.cart.read";
    private const string WriteScope = "customer.cart.write";
    private static bool CanRead(CustomerOAuth.Delegation a) => a.Scopes.Contains(ReadScope, StringComparer.Ordinal);
    private static bool CanWrite(HttpContext http, CustomerOAuth.Delegation a) =>
        CanRead(a) && a.Scopes.Contains(WriteScope, StringComparer.Ordinal) &&
        http.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("AgentInterface:CartWritesEnabled");
    public static async Task AddAuthorizedTools(HttpContext http, McpServerPrimitiveCollection<McpServerTool> tools)
    {
        var actor = await CustomerReadTools.Resolve(http);
        if (actor == null || !CanRead(actor)) return;
        var names = new List<string> { nameof(Get), nameof(Validate), nameof(Preview), nameof(Coupon) };
        if (CanWrite(http, actor)) names.AddRange([nameof(Add), nameof(Update), nameof(Remove)]);
        foreach (var method in names)
            tools.Add(McpServerTool.Create(typeof(CustomerCartTools).GetMethod(method)!,
                target: null, options: new() { Services = http.RequestServices }));
    }
    private static async Task<CustomerOAuth.Delegation?> Actor(IHttpContextAccessor accessor, bool write)
    {
        if (accessor.HttpContext is not { } http) return null;
        var a = await CustomerReadTools.Resolve(http);
        return a != null && CanRead(a) && (!write || CanWrite(http, a)) ? a : null;
    }
    private static async Task<CartResult> Read(IHttpContextAccessor accessor, ISender sender, string? code, CancellationToken ct)
    {
        var a = await Actor(accessor, false);
        return a == null ? new("forbidden", null) : await sender.Send(new ReadMyCart(a.CustomerId, code), ct);
    }
    private static async Task<CartResult> Change(IHttpContextAccessor accessor, ISender sender, string revision, CartChange change, int id, int quantity, CancellationToken ct)
    {
        var a = await Actor(accessor, true);
        return a == null ? new("forbidden", null) : await sender.Send(new ChangeMyCart(a.CustomerId, revision, change, id, quantity), ct);
    }

    [McpServerTool(Name = "get_my_cart", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read your own cart, current offer prices and revision. No reservation or checkout.")]
    public static Task<CartResult> Get(IHttpContextAccessor accessor, ISender sender, CancellationToken cancellationToken = default)
        => Read(accessor, sender, null, cancellationToken);

    [McpServerTool(Name = "validate_cart", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Check cart validity, editable status, product visibility and inventory. No mutation.")]
    public static Task<CartResult> Validate(IHttpContextAccessor accessor, ISender sender, CancellationToken cancellationToken = default)
        => Read(accessor, sender, null, cancellationToken);

    [McpServerTool(Name = "preview_cart_total", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Estimate merchandise total in toman, optionally with a coupon. Excludes shipping and is not a checkout quote.")]
    public static Task<CartResult> Preview(IHttpContextAccessor accessor, ISender sender, string? coupon = null, CancellationToken cancellationToken = default)
        => Read(accessor, sender, coupon, cancellationToken);

    [McpServerTool(Name = "validate_discount_code", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Check a coupon against your current cart without applying or consuming it.")]
    public static Task<CartResult> Coupon(IHttpContextAccessor accessor, ISender sender, string code, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(code) ? Task.FromResult(new CartResult("invalid_request", null)) : Read(accessor, sender, code, cancellationToken);

    [McpServerTool(Name = "add_cart_item", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Add quantity for a visible offer using the latest revision. On conflict or unknown outcome read the cart, do not automatically retry.")]
    public static Task<CartResult> Add(IHttpContextAccessor accessor, ISender sender, string expectedRevision, int offerId, int quantity, CancellationToken cancellationToken = default)
        => Change(accessor, sender, expectedRevision, CartChange.Add, offerId, quantity, cancellationToken);

    [McpServerTool(Name = "update_cart_item", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Set the absolute quantity of an owned cart item using the latest revision. No checkout.")]
    public static Task<CartResult> Update(IHttpContextAccessor accessor, ISender sender, string expectedRevision, int itemId, int quantity, CancellationToken cancellationToken = default)
        => Change(accessor, sender, expectedRevision, CartChange.SetQuantity, itemId, quantity, cancellationToken);

    [McpServerTool(Name = "remove_cart_item", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Remove one owned cart item using the latest revision. No bulk deletion or checkout.")]
    public static Task<CartResult> Remove(IHttpContextAccessor accessor, ISender sender, string expectedRevision, int itemId, CancellationToken cancellationToken = default)
        => Change(accessor, sender, expectedRevision, CartChange.Remove, itemId, 0, cancellationToken);
}
