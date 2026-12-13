using Api.Security;
using global::Application.Capabilities.Admin;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Api.AgentInterface;

public sealed record McpAdminResult(string Profile, [property: JsonPropertyName("status_code")] int StatusCode, JsonElement Payload);
public static class WorkloadAdminTools
{
    public const string Profile = "admin-read-mcp-v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly (string Scope, string Method)[] Tools =
    [
        (ServiceIdentityPolicies.CatalogScope, nameof(Products)),
        (ServiceIdentityPolicies.InventoryScope, nameof(LowStock)),
        (ServiceIdentityPolicies.PricingScope, nameof(Price)),
        (ServiceIdentityPolicies.DiscountsScope, nameof(Discounts)),
        (ServiceIdentityPolicies.OrdersScope, nameof(OrderSummary))
    ];
    public static async Task<string?> AuthorizedScope(HttpContext? http)
    {
        if (http is null || http.Request.Path.Value != ServiceIdentityHosting.McpPath) return null;
        var auth = await http.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!auth.Succeeded || auth.Principal is not { } principal) return null;
        var scopes = principal.GetScopes();
        if (scopes.Length != 1 || !ServiceIdentityPolicies.AdminScopes.Contains(scopes[0], StringComparer.Ordinal)) return null;
        return (await http.RequestServices.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(principal, http, ServiceIdentityPolicies.AdminPolicy(scopes[0]))).Succeeded ? scopes[0] : null;
    }
    public static void AddAuthorizedTool(HttpContext http, McpServerPrimitiveCollection<McpServerTool> tools, string scope)
    {
        var method = Tools.Single(t => t.Scope == scope).Method;
        tools.Add(McpServerTool.Create(typeof(WorkloadAdminTools).GetMethod(method)!,
            target: null, options: new() { Services = http.RequestServices, SerializerOptions = Json }));
    }
    private static async Task<bool> Allowed(IServiceProvider services, string scope) =>
        await AuthorizedScope(services.GetRequiredService<IHttpContextAccessor>().HttpContext) == scope;
    private static CallToolResult Result(int status, object payload)
    {
        var envelope = JsonSerializer.SerializeToElement(new McpAdminResult(Profile, status, JsonSerializer.SerializeToElement(payload, Json)), Json);
        return new CallToolResult { IsError = status >= 400, StructuredContent = envelope,
            Content = [new TextContentBlock { Text = envelope.GetRawText() }] };
    }
    private static CallToolResult Denied() => Result(403, new { error = "scope_denied" });
    private static CallToolResult Invalid() => Result(422, new { error = "invalid_input" });

    [McpServerTool(Name = "list_admin_products", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpAdminResult))]
    [Description("Bounded nondeleted catalog inventory, including inactive products. No supplier/customer details. Exclusive afterId, take 1-30.")]
    public static async Task<CallToolResult> Products(IServiceProvider services, int afterId = 0, int take = 20,
        bool inactiveOnly = false, CancellationToken cancellationToken = default)
    {
        if (!await Allowed(services, ServiceIdentityPolicies.CatalogScope)) return Denied();
        if (!AdminReadHandler.ValidPage(afterId, take)) return Invalid();
        return Result(200, await services.GetRequiredService<ISender>().Send(new ListAdminProducts(afterId, take, inactiveOnly), cancellationToken));
    }

    [McpServerTool(Name = "list_admin_low_stock", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpAdminResult))]
    [Description("Nondeleted offer inventory at or below threshold 0-1000; includes inactive offers for review. Not a reservation.")]
    public static async Task<CallToolResult> LowStock(IServiceProvider services, int afterId = 0, int take = 20, int maxInventory = 5,
        CancellationToken cancellationToken = default)
    {
        if (!await Allowed(services, ServiceIdentityPolicies.InventoryScope)) return Denied();
        if (!AdminReadHandler.ValidPage(afterId, take) || maxInventory is < 0 or > 1000) return Invalid();
        return Result(200, await services.GetRequiredService<ISender>().Send(new ListAdminLowStock(afterId, take, maxInventory), cancellationToken));
    }

    [McpServerTool(Name = "get_admin_offer_price", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpAdminResult))]
    [Description("Inspect stored base and current domain-calculated effective offer price in toman. No price change or checkout quote.")]
    public static async Task<CallToolResult> Price(IServiceProvider services, int offerId, CancellationToken cancellationToken = default)
    {
        if (!await Allowed(services, ServiceIdentityPolicies.PricingScope)) return Denied();
        if (offerId <= 0) return Invalid();
        var result = await services.GetRequiredService<ISender>().Send(new GetAdminOfferPrice(offerId), cancellationToken);
        return result is null ? Result(404, new { error = "not_found" }) : Result(200, result);
    }

    [McpServerTool(Name = "list_admin_discounts", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpAdminResult))]
    [Description("Inspect nondeleted product-offer discount definitions including inactive/expired. No coupon codes or user-specific data.")]
    public static async Task<CallToolResult> Discounts(IServiceProvider services, int afterId = 0, int take = 20,
        CancellationToken cancellationToken = default)
    {
        if (!await Allowed(services, ServiceIdentityPolicies.DiscountsScope)) return Denied();
        if (!AdminReadHandler.ValidPage(afterId, take)) return Invalid();
        return Result(200, await services.GetRequiredService<ISender>().Send(new ListAdminDiscounts(afterId, take), cancellationToken));
    }

    [McpServerTool(Name = "get_admin_order_summary", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpAdminResult))]
    [Description("Aggregate stored order-status counts for 1-90 days. No order IDs, customer data, revenue, payments or state changes.")]
    public static async Task<CallToolResult> OrderSummary(IServiceProvider services, int days = 30, CancellationToken cancellationToken = default)
    {
        if (!await Allowed(services, ServiceIdentityPolicies.OrdersScope)) return Denied();
        if (days is < 1 or > 90) return Invalid();
        return Result(200, await services.GetRequiredService<ISender>().Send(new GetAdminOrderSummary(days), cancellationToken));
    }
}
