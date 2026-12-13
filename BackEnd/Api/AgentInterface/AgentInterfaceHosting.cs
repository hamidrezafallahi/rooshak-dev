using System.ComponentModel;
using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

namespace Api.AgentInterface;

// Anonymous read-only resource; no business commands or protected tools.
public static class AgentInterfaceHosting
{
    public const string Path = "/mcp";
    public const int MaxBodyBytes = 32 * 1024;

    public static bool AddPilot(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        if (!config.GetValue<bool>("AgentInterface:Enabled")) return false;
        if (!env.IsDevelopment() && !env.IsStaging())
            throw new InvalidOperationException("MCP pilot is restricted to Development or Staging.");
        _ = ExpectedOrigin(config);
        services.AddMcpServer().WithHttpTransport(options =>
        {
            options.SessionMode = HttpServerSessionMode.Stateless;
            options.ConfigureSessionOptions = (http, session, ct) =>
            {
                var tools = new McpServerPrimitiveCollection<McpServerTool>();
                if (http.Request.Path.Value == Path)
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
                session.ToolCollection = tools;
                return Task.CompletedTask;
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
        var expected = ExpectedOrigin(app.Configuration);
        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments(Path))
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers["X-Request-Id"] = http.TraceIdentifier;
                if (http.Request.Path.Value != Path)
                { http.Response.StatusCode = 404; return; }
                if (!http.Request.IsHttps ||
                    !string.Equals(http.Request.Host.Host, expected.Host, StringComparison.OrdinalIgnoreCase) ||
                    (http.Request.Host.Port ?? 443) != expected.Port ||
                    http.Request.Headers.ContainsKey("Origin"))
                { http.Response.StatusCode = 403; return; }
                var size = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (size is { IsReadOnly: false }) size.MaxRequestBodySize = MaxBodyBytes;
                if (http.Request.ContentLength > MaxBodyBytes)
                { http.Response.StatusCode = 413; return; }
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
                    app.Logger.LogInformation("MCP public request {TraceId} completed with {StatusCode}",
                        http.TraceIdentifier, http.Response.StatusCode);
                }
                return;
            }
            await next(http);
        });
    }

    public static void MapPilot(WebApplication app) => app.MapMcp(Path).AllowAnonymous();
}

public sealed record StoreInfo(string Site, string Capability, bool BusinessToolsEnabled);

public static class FoundationTools
{
    [McpServerTool(Name = "get_store_info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Returns Rooshak public discovery identity. No transactional tools or commerce health guarantee.")]
    public static StoreInfo GetStoreInfo() => new("Rooshak", "public-discovery", true);
}
