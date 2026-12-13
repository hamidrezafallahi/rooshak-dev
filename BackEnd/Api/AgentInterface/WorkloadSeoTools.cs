using Api.Security;
using global::Application.Common.Interfaces;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenIddict.Validation.AspNetCore;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Api.AgentInterface;

public sealed record McpSeoResult(string Profile, [property: JsonPropertyName("status_code")] int StatusCode, JsonElement Payload);
public sealed record SeoInventorySummary(DateTime GeneratedAtUtc, int ActiveBlogs, int InactiveBlogs,
    int ActiveProducts, int ActiveCategories, int ActiveBrands, int WeakMetaCount, int StaleBlogCount,
    int StaleDays, string DataSource, string TrafficAnalytics);

/// <summary>Separate read-only reporting profile; never calls REST or exposes draft content, network probes or mutations.</summary>
public static class WorkloadSeoTools
{
    public const string Profile = "seo-ops-mcp-v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Methods = [nameof(Inventory), nameof(MetaAudit), nameof(RefreshCandidates), nameof(InternalLinks)];
    public static async Task<bool> IsAuthorized(HttpContext? http)
    {
        if (http is null || http.Request.Path.Value != ServiceIdentityHosting.McpPath) return false;
        var auth = await http.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        return auth.Succeeded && auth.Principal is { } principal &&
            (await http.RequestServices.GetRequiredService<IAuthorizationService>()
                .AuthorizeAsync(principal, http, ServiceIdentityPolicies.SeoPolicy)).Succeeded;
    }
    public static void AddTools(HttpContext http, McpServerPrimitiveCollection<McpServerTool> tools)
    {
        foreach (var name in Methods)
            tools.Add(McpServerTool.Create(typeof(WorkloadSeoTools).GetMethod(name)!,
                target: null, options: new() { Services = http.RequestServices, SerializerOptions = Json }));
    }
    private static Task<bool> Authorized(IServiceProvider services) =>
        IsAuthorized(services.GetRequiredService<IHttpContextAccessor>().HttpContext);
    private static CallToolResult Result(int status, object payload)
    {
        var envelope = JsonSerializer.SerializeToElement(new McpSeoResult(Profile, status,
            JsonSerializer.SerializeToElement(payload, Json)), Json);
        return new CallToolResult { IsError = status >= 400, StructuredContent = envelope,
            Content = [new TextContentBlock { Text = envelope.GetRawText() }] };
    }
    private static CallToolResult Denied() => Result(403, new { error = "scope_denied" });
    private static CallToolResult Invalid() => Result(422, new { error = "invalid_input" });

    [McpServerTool(Name = "get_admin_seo_inventory", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpSeoResult))]
    [Description("Aggregate stored content inventory and metadata quality counts. No draft details, visitors, conversion or traffic metrics.")]
    public static async Task<CallToolResult> Inventory(IServiceProvider services, int staleDays = 90, CancellationToken cancellationToken = default)
    {
        if (!await Authorized(services)) return Denied();
        if (staleDays is < 7 or > 730) return Invalid();
        var report = await services.GetRequiredService<ISeoOpsService>().GetSnapshotAsync(staleDays, 1, cancellationToken);
        return Result(200, new SeoInventorySummary(report.GeneratedAtUtc, report.ActiveBlogs, report.InactiveBlogs,
            report.ActiveProducts, report.ActiveCategories, report.ActiveBrands, report.WeakMetaCount,
            report.StaleBlogCount, staleDays, "stored_seo_inventory", "not_supported"));
    }

    [McpServerTool(Name = "audit_article_metadata", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpSeoResult))]
    [Description("List published article titles/metadata with quality issues. Limit 1-30. No update is performed.")]
    public static async Task<CallToolResult> MetaAudit(IServiceProvider services, int take = 20, CancellationToken cancellationToken = default)
    {
        if (!await Authorized(services)) return Denied();
        if (take is < 1 or > 30) return Invalid();
        return Result(200, await services.GetRequiredService<ISeoOpsService>().GetMetaAuditAsync(take, cancellationToken));
    }

    [McpServerTool(Name = "list_article_refresh_candidates", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpSeoResult))]
    [Description("List published stale articles by stored update/create age. Stale days 7-730, limit 1-30. Not traffic analytics.")]
    public static async Task<CallToolResult> RefreshCandidates(IServiceProvider services, int staleDays = 90, int take = 20,
        CancellationToken cancellationToken = default)
    {
        if (!await Authorized(services)) return Denied();
        if (staleDays is < 7 or > 730 || take is < 1 or > 30) return Invalid();
        return Result(200, await services.GetRequiredService<ISeoOpsService>().GetRefreshCandidatesAsync(staleDays, take, cancellationToken));
    }

    [McpServerTool(Name = "suggest_article_internal_links", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpSeoResult))]
    [Description("Suggest visible public link targets for a published article. Limit 1-20. Suggestions only, no edits.")]
    public static async Task<CallToolResult> InternalLinks(IServiceProvider services, int blogId, int take = 8,
        CancellationToken cancellationToken = default)
    {
        if (!await Authorized(services)) return Denied();
        if (blogId <= 0 || take is < 1 or > 20) return Invalid();
        var result = await services.GetRequiredService<ISeoOpsService>().SuggestInternalLinksAsync(blogId, take, cancellationToken, publishedOnly: true);
        return result is null ? Result(404, new { error = "not_found" }) : Result(200, result);
    }
}
