using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using global::Application.Capabilities.Customer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;

namespace Api.Security;

public static class CustomerCheckoutApprovalEndpoints
{
    public static readonly string[] RequiredScopes = ["customer.checkout.read", "customer.checkout.write", "customer.cart.read", "customer.addresses.read"];
    public static bool Enabled(IConfiguration cfg) => CustomerOAuth.Enabled(cfg) &&
        cfg.GetValue<bool>("AgentInterface:CheckoutApprovalsEnabled") &&
        Encoding.UTF8.GetByteCount(cfg["CustomerCheckout:ApprovalSecret"] ?? "") >= 32;

    // Separate activation for actual reservation. Disabled until operator completes lifecycle validation.
    public static bool CommitEnabled(IConfiguration cfg) => Enabled(cfg) &&
        cfg.GetValue<bool>("AgentInterface:CheckoutCommitEnabled") &&
        cfg.GetValue<bool>("AgentInterface:CheckoutReservationExpiryEnabled");
    private static bool CorrectOrigin(HttpContext ctx, IConfiguration cfg)
    {
        var uri = new Uri(CustomerOAuth.Resource(cfg));
        return ctx.Request.IsHttps && string.Equals(ctx.Request.Host.Host, uri.Host, StringComparison.OrdinalIgnoreCase) &&
            (ctx.Request.Host.Port ?? 443) == uri.Port;
    }
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/customer-oauth/checkout/{id:guid}", Review).RequireAuthorization(CustomerOAuth.HumanPolicy);
        app.MapPost("/api/customer-oauth/checkout/{id:guid}", Decide).RequireAuthorization(CustomerOAuth.HumanPolicy);
    }
    private static async Task<int?> Human(HttpContext ctx)
    {
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!Enabled(cfg) || !CorrectOrigin(ctx, cfg)) return null;
        var auth = await ctx.AuthenticateAsync("Bearer");
        return auth.Succeeded && int.TryParse(auth.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var actor) && actor > 0
            ? actor : null;
    }
    private static void NoStore(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    }
    private static IResult Error(string? error) => Results.Json(new { error }, statusCode: error switch
    {
        "not_found" => 404, "forbidden" => 403, "invalid_request" => 400, "outcome_unknown" => 503, _ => 409
    });

    private static async Task<IResult> Review(Guid id, HttpContext ctx, [Microsoft.AspNetCore.Mvc.FromServices] CustomerCheckoutApproval service)
    {
        NoStore(ctx);
        var actor = await Human(ctx);
        if (actor == null) return Results.NotFound();
        var result = await service.Review(actor.Value, id, (binding, _) => CustomerOAuth.IsLiveCheckoutGrant(ctx, binding), ctx.RequestAborted);
        if (result.Error != null) return Error(result.Error);
        // Human display uses decimal strings; JavaScript numbers cannot represent every stored money value exactly.
        static string Money(decimal v) => v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        var review = result.Review!;
        var q = review.Quote;
        var r = review.Receipt;
        return Results.Ok(new
        {
            review = new
            {
                receipt = new { r.OperationId, r.State, r.QuoteRevision, finalPrice = Money(r.FinalPrice), r.PriceUnit,
                    r.ApprovalExpiresUnix, r.OrderId, r.ReservationExpiresUnix, r.PaymentState },
                review.ClientId, review.AddressName, review.FullAddress, review.City, review.State, review.PostalCode, review.PhoneNumber,
                quote = new
                {
                    items = q.Items.Select(i => new { i.Name, i.VariantName, i.VariantValue, i.Quantity, unitPrice = i.UnitPrice.ToString("G29", System.Globalization.CultureInfo.InvariantCulture) }),
                    merchandiseSubtotal = Money(q.MerchandiseSubtotal), productDiscount = Money(q.ProductDiscount),
                    couponDiscount = Money(q.CouponDiscount), shippingCost = Money(q.ShippingCost), finalPrice = Money(q.FinalPrice),
                    q.ShippingMethodTitle, q.PaymentMethodTitle, q.PriceUnit
                }
            },
            commitEnabled = CommitEnabled(ctx.RequestServices.GetRequiredService<IConfiguration>())
        });
    }

    // Signature generated only by the trusted storefront server after an explicit same-origin
    // form submission. Bound to human access token, operation, quote, decision, resource and expiry.
    public static string Sign(string secret, string accessToken, Guid id, string revision, string decision, long expires, string resource)
    {
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accessToken))).ToLowerInvariant();
        var payload = string.Join("\n", "rooshak-checkout-approval-v1", id.ToString("D"), revision, decision,
            expires.ToString(System.Globalization.CultureInfo.InvariantCulture), resource, tokenHash);
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
    private static async Task<IResult> Decide(Guid id, HttpContext ctx, [Microsoft.AspNetCore.Mvc.FromServices] CustomerCheckoutApproval service)
    {
        NoStore(ctx);
        var actor = await Human(ctx);
        if (actor == null) return Results.NotFound();
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 4096;
        if (ctx.Request.ContentLength is > 4096 || !ctx.Request.HasFormContentType) return Error("invalid_request");
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var keys = new[] { "revision", "decision", "expires", "signature" };
        if (form.Count != keys.Length || keys.Any(k => form[k].Count != 1)) return Error("invalid_request");
        var revision = form["revision"].ToString();
        var decision = form["decision"].ToString();
        var signature = form["signature"].ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !CustomerCartHandler.ValidRevision(revision) || !CustomerCartHandler.ValidRevision(signature) ||
            decision is not ("approve" or "deny") || !long.TryParse(form["expires"].ToString(), out var expires) ||
            expires <= now || expires > now + 60) return Error("forbidden");
        var expected = Sign(cfg["CustomerCheckout:ApprovalSecret"]!, authorization[7..], id, revision, decision, expires, CustomerOAuth.Resource(cfg));
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature), Convert.FromHexString(expected))) return Error("forbidden");
        if (decision == "approve" && !CommitEnabled(cfg)) return Error("forbidden");
        var result = await service.Decide(actor.Value, id, revision, decision == "approve",
            (binding, _) => CustomerOAuth.IsLiveCheckoutGrant(ctx, binding), ctx.RequestAborted);
        return result.Error == null ? Results.Ok(result.Receipt) : Error(result.Error);
    }
}
