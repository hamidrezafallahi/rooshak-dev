using global::Application.Common.Interfaces;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using global::Application.Capabilities.Customer;
using Infrastructure.Services.payment;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Api.Security;

// Pilot deliberately supports only sandbox, with separate start and reconciliation switches.
// Keep reconciliation enabled when starts are paused. Human action is independent of OAuth delegation.
public static class ManagedPaymentEndpoints
{
    public static ManagedZarinpalSettings? Settings(IConfiguration cfg, IWebHostEnvironment env)
    {
        if (!env.IsDevelopment() && !env.IsStaging()) return null;
        if (!CustomerOAuth.Enabled(cfg) || !cfg.GetValue<bool>("AgentInterface:ManagedPaymentReconciliationEnabled") ||
            Encoding.UTF8.GetByteCount(cfg["CustomerCheckout:PaymentSecret"] ?? "") < 32 ||
            cfg["ManagedPayment:Profile"] != "sandbox" ||
            !Guid.TryParseExact(cfg["ManagedPayment:MerchantId"], "D", out var merchant) || merchant == Guid.Empty ||
            cfg["ManagedPayment:MethodCode"] is not { Length: >= 1 and <= 50 } code) return null;
        try { return ManagedZarinpalSettings.Create("sandbox", merchant, code, CustomerOAuth.ConsentOrigin(cfg)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    private static bool StartEnabled(IConfiguration cfg, PaymentProviderResolver providers, ManagedZarinpalSettings settings) =>
        CustomerCheckoutApprovalEndpoints.CommitEnabled(cfg) && cfg.GetValue<bool>("AgentInterface:ManagedPaymentStartEnabled") &&
        providers.ResolveForNew(settings.Identity.MethodCode, PaymentEnvironment.Test, managed: true)?.Configuration.ProviderCode == "Zarinpal";

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/customer-oauth/managed-payment/{id:guid}", Review).RequireAuthorization(CustomerOAuth.HumanPolicy);
        app.MapPost("/api/customer-oauth/managed-payment/{id:guid}", Act).RequireAuthorization(CustomerOAuth.HumanPolicy);
    }
    private static async Task<int?> Human(HttpContext ctx, IConfiguration cfg)
    {
        var resource = new Uri(CustomerOAuth.Resource(cfg));
        if (!ctx.Request.IsHttps || !string.Equals(ctx.Request.Host.Host, resource.Host, StringComparison.OrdinalIgnoreCase) ||
            (ctx.Request.Host.Port ?? 443) != resource.Port) return null;
        var auth = await ctx.AuthenticateAsync("Bearer");
        return auth.Succeeded && int.TryParse(auth.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var actor) &&
            actor > 0 ? actor : null;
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

    public static string Sign(string secret, string accessToken, Guid id, string revision, string action, long expires, string resource)
    {
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accessToken))).ToLowerInvariant();
        var payload = string.Join("\n", "rooshak-managed-payment-v1", id.ToString("D"), revision, action,
            expires.ToString(System.Globalization.CultureInfo.InvariantCulture), resource, tokenHash);
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static async Task<IResult> Review(Guid id, HttpContext ctx, [FromServices] ManagedPaymentOrchestrator service)
    {
        NoStore(ctx);
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var settings = Settings(cfg, ctx.RequestServices.GetRequiredService<IWebHostEnvironment>());
        if (settings == null) return Results.NotFound();
        var actor = await Human(ctx, cfg);
        if (actor == null) return Results.NotFound();
        var result = await service.View(actor.Value, id, settings, ctx.RequestAborted);
        if (result.Error != null) return Error(result.Error);
        var v = result.View!;
        return Results.Ok(new
        {
            v.OperationId, v.QuoteRevision, v.OrderId, v.OrderState, v.PaymentState,
            amountToman = v.AmountToman.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            v.AmountRial, canStart = v.CanStart && StartEnabled(cfg, ctx.RequestServices.GetRequiredService<PaymentProviderResolver>(), settings), v.CanVerify, v.ReservationExpiresUnix, v.AttemptId,
            profile = settings.Profile
        });
    }

    private static async Task<IResult> Act(Guid id, HttpContext ctx, [FromServices] ManagedPaymentOrchestrator service)
    {
        NoStore(ctx);
        var cfg = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var settings = Settings(cfg, ctx.RequestServices.GetRequiredService<IWebHostEnvironment>());
        if (settings == null) return Results.NotFound();
        var actor = await Human(ctx, cfg);
        if (actor == null) return Results.NotFound();
        var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 4096;
        if (ctx.Request.ContentLength is > 4096 ||
            !string.Equals(ctx.Request.ContentType?.Split(';')[0].Trim(), "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return Error("invalid_request");
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var keys = new[] { "revision", "action", "expires", "signature" };
        if (form.Count != keys.Length || keys.Any(k => form[k].Count != 1)) return Error("invalid_request");
        var revision = form["revision"].ToString();
        var action = form["action"].ToString();
        var signature = form["signature"].ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !CustomerCartHandler.ValidRevision(revision) || !CustomerCartHandler.ValidRevision(signature) ||
            action is not ("start" or "verify") || !long.TryParse(form["expires"].ToString(), out var expires) ||
            expires <= now || expires > now + 60) return Error("forbidden");
        var expected = Sign(cfg["CustomerCheckout:PaymentSecret"]!, authorization[7..], id, revision, action, expires, CustomerOAuth.Resource(cfg));
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature), Convert.FromHexString(expected))) return Error("forbidden");
        if (action == "start" && !StartEnabled(cfg, ctx.RequestServices.GetRequiredService<PaymentProviderResolver>(), settings)) return Error("forbidden");

        HumanPaymentResult result;
        try
        {
            result = action == "start" ? await service.Start(actor.Value, id, revision, settings, ctx.RequestAborted) :
                await service.Verify(actor.Value, id, revision, settings, ctx.RequestAborted);
        }
        catch (OperationCanceledException) { return Error("outcome_unknown"); }
        catch (Exception ex)
        {
            // Do not leak provider response, URL, credentials or exception message.
            ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("ManagedPayment")
                .LogError("Managed payment operation {OperationId} could not complete ({ErrorType}).", id, ex.GetType().Name);
            return Error("outcome_unknown");
        }
        if (result.Error != null) return Error(result.Error);
        var receipt = result.Receipt!;
        return Results.Ok(new
        {
            receipt.OperationId, receipt.AttemptId, receipt.OrderId, receipt.State,
            amountToman = receipt.AmountToman.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            receipt.AmountRial, receipt.Currency, receipt.SettledUnix, result.PaymentUrl
        });
    }
}
