using System.Net;
using Application.Capabilities.PublicDiscovery;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.ValueObjects;
using OnlineShop.Domain.Interfaces;
using OnlineShop.Infrastructure.Persistence;
using OnlineShop.Infrastructure.Repositories;
using Domain.Interfaces;
using Infrastructure.Repository;
using ModelContextProtocol.Client;
using System.Text.Json;
using Api.AgentInterface;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Application.Tests;

public class McpFoundationTests
{
    private static WebApplicationBuilder Builder(string environment, bool enabled, string origin = "https://shop.example.test")
    {
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        b.WebHost.UseTestServer();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentInterface:Enabled"] = enabled.ToString(),
            ["AgentInterface:PublicOrigin"] = origin
        });
        return b;
    }

    [Fact]
    public async Task Disabled_pilot_has_no_route()
    {
        var b = Builder(Environments.Development, false);
        Assert.False(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        await app.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetTestClient().GetAsync("/mcp")).StatusCode);
    }

    [Fact]
    public void Production_enablement_is_rejected()
    {
        var b = Builder(Environments.Production, true);
        Assert.Throws<InvalidOperationException>(() => AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
    }

    [Theory]
    [InlineData("http://shop.example.test")]
    [InlineData("https://shop.example.test/path")]
    [InlineData("https://shop.example.test?x=1")]
    public void Invalid_origin_is_rejected(string origin)
    {
        var b = Builder(Environments.Staging, true, origin);
        Assert.Throws<InvalidOperationException>(() => AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
    }

    [Fact]
    public async Task Guard_rejects_wrong_host_http_browser_origin_and_protected_paths()
    {
        var b = Builder(Environments.Staging, true);
        Assert.True(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        AgentInterfaceHosting.UseTransportGuard(app);
        AgentInterfaceHosting.MapPilot(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://shop.example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("http://shop.example.test/mcp")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("https://other.example.test/mcp")).StatusCode);
        using var browser = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        browser.Headers.TryAddWithoutValidation("Origin", "https://shop.example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(browser)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/mcp/customer")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/mcp/service")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/mcp/admin")).StatusCode);
        using var payload = new StringContent(new string('x', AgentInterfaceHosting.MaxBodyBytes + 1));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/mcp", payload)).StatusCode);
    }

    [Fact]
    public async Task Sdk_discovery_and_invocation_expose_only_public_read_tools()
    {
        var b = Builder(Environments.Staging, true);
        var databaseName = Guid.NewGuid().ToString();
        b.Services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(databaseName));
        b.Services.AddScoped<IProductRepository, ProductRepository>();
        b.Services.AddScoped<IBrandRepository, BrandRepository>();
        b.Services.AddScoped<ICategoryRepository, CategoryRepository>();
        b.Services.AddScoped<IBlogRepository, BlogRepository>();
        b.Services.AddScoped<IFaqRepository, FaqRepository>();
        b.Services.AddScoped<IShippingMethodRepository, ShippingMethodRepository>();
        b.Services.AddMediatR(o =>
        {
            o.TypeEvaluator = type => type == typeof(PublicDiscoveryHandler);
            o.RegisterServicesFromAssemblyContaining<PublicDiscoveryHandler>();
        });
        Assert.True(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var visible = Brand.Create("public-fixture", "description", 1);
            var inactive = Brand.Create("inactive-secret", "description", 1);
            inactive.SetActive(false, 1);
            var deleted = Brand.Create("deleted-secret", "description", 1);
            deleted.Delete(1);
            db.Brands.AddRange(visible, inactive, deleted, Brand.Create("public-second", "description", 1));
            var category = Category.Create("sample", "description", "sample", "description", false, true, null, 1);
            db.Categories.Add(category);
            await db.SaveChangesAsync();
            var publicProduct = Product.Create("sample-public-product", "description", category.Id, visible.Id, new ProductDimensions(null, null, null, null), 1);
            var inactiveProduct = Product.Create("sample-inactive-secret", "description", category.Id, visible.Id, new ProductDimensions(null, null, null, null), 1);
            inactiveProduct.SetActive(false, 1);
            var hiddenBrandProduct = Product.Create("sample-hidden-brand", "description", category.Id, inactive.Id, new ProductDimensions(null, null, null, null), 1);
            db.Products.AddRange(publicProduct, inactiveProduct, hiddenBrandProduct);
            await db.SaveChangesAsync();
        }
        AgentInterfaceHosting.UseTransportGuard(app);
        AgentInterfaceHosting.MapPilot(app);
        app.MapGet("/baseline-rest", () => "rest-ok");
        await app.StartAsync();
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://shop.example.test/");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var transport = new HttpClientTransport(new()
        {
            Endpoint = new Uri("https://shop.example.test/mcp"),
            Name = "Rooshak-CI"
        }, http);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal(new[] { "get_article", "get_faq", "get_product_details", "get_product_specifications", "get_store_info", "list_brands", "list_categories", "list_shipping_methods", "search_articles", "search_products" }, tools.Select(t => t.Name).Order().ToArray());
        Assert.All(tools, tool => Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint == true));
        Assert.DoesNotContain("sender", tools.Single(t => t.Name == "search_products").ProtocolTool.InputSchema.GetRawText());
        var result = await client.CallToolAsync("get_store_info", new Dictionary<string, object?>(),
            cancellationToken: timeout.Token);
        Assert.NotEqual(true, result.IsError);
        var json = JsonSerializer.Serialize(result);
        Assert.Contains("Rooshak", json);
        Assert.Contains("public-discovery", json);
        var brands = await client.CallToolAsync("list_brands", new Dictionary<string, object?> { ["limit"] = 1 }, cancellationToken: timeout.Token);
        var brandJson = JsonSerializer.Serialize(brands);
        Assert.NotEqual(true, brands.IsError);
        Assert.Contains("public-fixture", brandJson);
        Assert.DoesNotContain("inactive-secret", brandJson);
        Assert.DoesNotContain("deleted-secret", brandJson);
        Assert.Contains("nextAfterId", brandJson, StringComparison.OrdinalIgnoreCase);
        var products = await client.CallToolAsync("search_products", new Dictionary<string, object?> { ["query"] = "sample" }, cancellationToken: timeout.Token);
        var productJson = JsonSerializer.Serialize(products);
        Assert.NotEqual(true, products.IsError);
        Assert.Contains("sample-public-product", productJson);
        Assert.DoesNotContain("sample-inactive-secret", productJson);
        Assert.DoesNotContain("sample-hidden-brand", productJson);
        var invalid = await client.CallToolAsync("list_brands", new Dictionary<string, object?> { ["limit"] = 21 }, cancellationToken: timeout.Token);
        Assert.Contains("invalid_request", JsonSerializer.Serialize(invalid));
        Assert.Equal("rest-ok", await http.GetStringAsync("/baseline-rest", timeout.Token));
    }

    [Fact]
    public void Foundation_tool_returns_only_constant_public_identity()
    {
        var info = FoundationTools.GetStoreInfo();
        Assert.Equal("Rooshak", info.Site);
        Assert.True(info.BusinessToolsEnabled);
    }
}
