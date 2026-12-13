using System.ComponentModel;
using Api.Security;
using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace Api.AgentInterface;

// Anonymous read-only resource; no business commands or protected tools.
public static class AgentInterfaceHosting
{
    public const string Path = "/mcp";
    public const int MaxBodyBytes = 32 * 1024;
    public const int MaxContentBodyBytes = 1024 * 1024;

    public static bool AddPilot(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        var publicEnabled = config.GetValue<bool>("AgentInterface:Enabled");
        var serviceEnabled = config.GetValue<bool>("AgentInterface:ServiceEnabled");
        var customerEnabled = config.GetValue<bool>("AgentInterface:CustomerEnabled");
        if (config.GetValue<bool>("AdminMcp:Enabled") && !serviceEnabled)
            throw new InvalidOperationException("Administrative MCP requires protected service MCP.");
        if (config.GetValue<bool>("SeoMcp:Enabled") && !serviceEnabled)
            throw new InvalidOperationException("SEO MCP requires protected service MCP.");
        if (config.GetValue<bool>("ContentIntegration:Enabled") && !serviceEnabled)
            throw new InvalidOperationException("Content integration requires protected service MCP.");
        if (!publicEnabled && !serviceEnabled && !customerEnabled) return false;
        // Production requires an independent operator opt-in; custom environments stay unsupported.
        if (!env.IsDevelopment() && !env.IsStaging() &&
            !(env.IsProduction() && config.GetValue<bool>("AgentInterface:ProductionEnabled")))
            throw new InvalidOperationException("Agent interface requires Development/Staging or explicit Production activation.");
        if (publicEnabled) _ = ExpectedOrigin(config);
        if (serviceEnabled && !config.GetValue<bool>("ServiceIdentity:Enabled"))
            throw new InvalidOperationException("Workload MCP requires service identity.");
        if (serviceEnabled) _ = ServiceIdentityHosting.Resource(config);
        if (customerEnabled && !CustomerOAuth.Enabled(config)) throw new InvalidOperationException("Customer MCP requires identity.");
        if (customerEnabled) _ = CustomerOAuth.Resource(config);
        services.AddHttpContextAccessor();
        services.AddMcpServer().WithHttpTransport(options =>
        {
            options.SessionMode = HttpServerSessionMode.Stateless;
            options.ConfigureSessionOptions = async (http, session, ct) =>
            {
                var tools = new McpServerPrimitiveCollection<McpServerTool>();
                if (publicEnabled && http.Request.Path.Value == Path)
                {
                    tools.Add(McpServerTool.Create(typeof(FoundationTools).GetMethod(nameof(FoundationTools.GetStoreInfo))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.SearchProducts))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.GetProductDetails))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.GetProductSpecifications))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.ListBrands))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.ListCategories))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.SearchArticles))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.GetArticle))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.GetFaq))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.ListShippingMethods))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.GetProductAvailability))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.ListPublicOffers))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.CompareProducts))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    tools.Add(McpServerTool.Create(typeof(PublicDiscoveryTools).GetMethod(nameof(PublicDiscoveryTools.GetPageMetadata))!,
                        target: null, options: new() { Services = http.RequestServices }));
                }
                else if (serviceEnabled && http.Request.Path.Value == ServiceIdentityHosting.McpPath)
                {
                    if (await WorkloadSeoTools.IsAuthorized(http))
                        WorkloadSeoTools.AddTools(http, tools);
                    else if (await WorkloadAdminTools.AuthorizedScope(http) is { } adminScope)
                        WorkloadAdminTools.AddAuthorizedTool(http, tools, adminScope);
                    else if (http.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("ContentIntegration:Enabled"))
                        await WorkloadContentTools.AddAuthorizedTools(http, tools);
                    else
                        tools.Add(McpServerTool.Create(typeof(ServiceIdentityTool).GetMethod(nameof(ServiceIdentityTool.Health))!,
                            target: null, options: new() { Services = http.RequestServices }));
                }
                else if (customerEnabled && http.Request.Path.Value == CustomerOAuth.McpPath)
                {
                    tools.Add(McpServerTool.Create(typeof(CustomerIdentityTool).GetMethod(nameof(CustomerIdentityTool.Health))!,
                        target: null, options: new() { Services = http.RequestServices }));
                    await CustomerReadTools.AddAuthorizedTools(http, tools);
                    await CustomerCartTools.AddAuthorizedTools(http, tools);
                    await CustomerCheckoutTools.AddAuthorizedTools(http, tools);
                    await CustomerCheckoutApprovalTools.AddAuthorizedTools(http, tools);
                }
                session.ToolCollection = tools;
            };
        });
        return true;
    }

    private static Uri ExpectedOrigin(IConfiguration config)
    {
        if (!Uri.TryCreate(config["AgentInterface:PublicOrigin"], UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("AgentInterface:PublicOrigin must be an HTTPS origin.");
        return uri;
    }

    public static void UseTransportGuard(WebApplication app)
    {
        var publicOrigin = app.Configuration.GetValue<bool>("AgentInterface:Enabled") ? ExpectedOrigin(app.Configuration) : null;
        var serviceOrigin = app.Configuration.GetValue<bool>("AgentInterface:ServiceEnabled") ? new Uri(ServiceIdentityHosting.Resource(app.Configuration)) : null;
        var customerOrigin = CustomerOAuth.Enabled(app.Configuration) ? new Uri(CustomerOAuth.Resource(app.Configuration)) : null;
        app.Use(async (http, next) =>
        {
            var service = http.Request.Path.Value is ServiceIdentityHosting.McpPath or ServiceIdentityHosting.MetadataPath;
            var customer = http.Request.Path.Value is CustomerOAuth.McpPath or CustomerOAuth.MetadataPath;
            if (http.Request.Path.StartsWithSegments(Path) || service || customer)
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers["X-Request-Id"] = http.TraceIdentifier;
                var expected = customer ? customerOrigin : service ? serviceOrigin : publicOrigin;
                if (expected is null || (!service && !customer && http.Request.Path.Value != Path))
                { http.Response.StatusCode = 404; return; }
                if (!http.Request.IsHttps ||
                    !string.Equals(http.Request.Host.Host, expected.Host, StringComparison.OrdinalIgnoreCase) ||
                    (http.Request.Host.Port ?? 443) != expected.Port ||
                    http.Request.Headers.ContainsKey("Origin"))
                { http.Response.StatusCode = 403; return; }
                var size = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
                var maxBody = http.Request.Path.Value == ServiceIdentityHosting.McpPath &&
                    app.Configuration.GetValue<bool>("ContentIntegration:Enabled") ? MaxContentBodyBytes : MaxBodyBytes;
                if (size is { IsReadOnly: false }) size.MaxRequestBodySize = maxBody;
                if (http.Request.ContentLength > maxBody)
                { http.Response.StatusCode = 413; return; }
                if (http.Request.Path.Value is ServiceIdentityHosting.McpPath or CustomerOAuth.McpPath)
                    http.Response.OnStarting(() =>
                    {
                        if (http.Response.StatusCode == 401)
                            http.Response.Headers.Append("WWW-Authenticate", $"Bearer resource_metadata=\"{expected.GetLeftPart(UriPartial.Authority)}{(customer ? CustomerOAuth.MetadataPath : ServiceIdentityHosting.MetadataPath)}\"");
                        return Task.CompletedTask;
                    });
                var original = http.RequestAborted;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(original);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                http.RequestAborted = deadline.Token;
                try { await next(http); }
                catch (OperationCanceledException) when (!original.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    if (http.Response.HasStarted) http.Abort();
                    else http.Response.StatusCode = 504;
                }
                finally
                {
                    http.RequestAborted = original;
                    app.Logger.LogInformation("MCP request {TraceId} completed with {StatusCode}",
                        http.TraceIdentifier, http.Response.StatusCode);
                }
                return;
            }
            await next(http);
        });
    }

    public static void MapPilot(WebApplication app)
    {
        if (app.Configuration.GetValue<bool>("AgentInterface:Enabled")) app.MapMcp(Path).AllowAnonymous();
        if (CustomerOAuth.Enabled(app.Configuration))
        {
            app.MapMcp(CustomerOAuth.McpPath).RequireAuthorization(CustomerOAuth.McpPolicy);
            app.MapGet(CustomerOAuth.MetadataPath, () => Results.Json(new
            {
                resource = CustomerOAuth.Resource(app.Configuration),
                authorization_servers = new[] { app.Configuration["ServiceIdentity:Issuer"] },
                scopes_supported = CustomerOAuth.Scopes,
                bearer_methods_supported = new[] { "header" }
            })).AllowAnonymous();
        }
        if (app.Configuration.GetValue<bool>("AgentInterface:ServiceEnabled"))
        {
            app.MapMcp(ServiceIdentityHosting.McpPath).RequireAuthorization(ServiceIdentityPolicies.EntryPolicy);
            app.MapGet(ServiceIdentityHosting.MetadataPath, () => Results.Json(new
            {
                resource = ServiceIdentityHosting.Resource(app.Configuration),
                authorization_servers = new[] { app.Configuration["ServiceIdentity:Issuer"] },
                scopes_supported = ServiceIdentityPolicies.Scopes,
                bearer_methods_supported = new[] { "header" }
            })).AllowAnonymous();
        }
    }
}

public sealed record StoreInfo(string Site, string Capability, bool BusinessToolsEnabled);

public static class FoundationTools
{
    [McpServerTool(Name = "get_store_info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Returns Rooshak public discovery identity. No transactional tools or commerce health guarantee.")]
    public static StoreInfo GetStoreInfo() => new("Rooshak", "public-discovery", true);
}
