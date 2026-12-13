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
using Domain.Entities;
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

    [Theory]
    [InlineData(Environments.Development, false)]
    [InlineData(Environments.Production, false)]
    [InlineData(Environments.Production, true)]
    public async Task Disabled_pilot_has_no_route(string environment, bool productionOptIn)
    {
        var b = Builder(environment, false);
        b.Configuration["AgentInterface:ProductionEnabled"] = productionOptIn.ToString();
        Assert.False(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        await app.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetTestClient().GetAsync("/mcp")).StatusCode);
    }

    [Theory]
    [InlineData(Environments.Production, null)]
    [InlineData(Environments.Production, "false")]
    [InlineData("Custom", "true")]
    public void Activation_without_production_opt_in_or_in_custom_environment_is_rejected(string environment, string? optIn)
    {
        var b = Builder(environment, true);
        if (optIn is not null) b.Configuration["AgentInterface:ProductionEnabled"] = optIn;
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

    [Theory]
    [InlineData(Environments.Staging)]
    [InlineData(Environments.Production)]
    public async Task Guard_rejects_wrong_host_http_browser_origin_and_protected_paths(string environment)
    {
        var b = Builder(environment, true);
        b.Configuration["AgentInterface:ProductionEnabled"] = (environment == Environments.Production).ToString();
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

    [Theory]
    [InlineData(Environments.Staging)]
    [InlineData(Environments.Production)]
    public async Task Sdk_discovery_and_invocation_expose_only_public_read_tools(string environment)
    {
        var b = Builder(environment, true);
        b.Configuration["AgentInterface:ProductionEnabled"] = (environment == Environments.Production).ToString();
        var databaseName = Guid.NewGuid().ToString();
        b.Services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(databaseName));
        b.Services.AddScoped<IProductRepository, ProductRepository>();
        b.Services.AddScoped<IBrandRepository, BrandRepository>();
        b.Services.AddScoped<ICategoryRepository, CategoryRepository>();
        b.Services.AddScoped<IBlogRepository, BlogRepository>();
        b.Services.AddScoped<IFaqRepository, FaqRepository>();
        b.Services.AddScoped<IShippingMethodRepository, ShippingMethodRepository>();
        b.Services.AddScoped<IProductOfferRepository, ProductOfferRepository>();
        b.Services.AddScoped<ISeoSettingRepository, SeoSettingRepository>();
        b.Services.AddMediatR(o =>
        {
            o.TypeEvaluator = type => type == typeof(PublicDiscoveryHandler) || type == typeof(PublicCommerceDiscoveryHandler);
            o.RegisterServicesFromAssemblyContaining<PublicDiscoveryHandler>();
        });
        Assert.True(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        int productId, secondId, hiddenId;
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
            var secondProduct = Product.Create("second-public", "description", category.Id, visible.Id, new ProductDimensions(null, null, null, null), 1);
            db.Products.AddRange(publicProduct, inactiveProduct, hiddenBrandProduct, secondProduct);
            var seller = User.Create("public-supplier", "private@example.test", "09000000000", "private-description");
            var inactiveSeller = User.Create("inactive-supplier", "inactive@example.test", "09000000001", "");
            inactiveSeller.SetActive(false, 1);
            db.Users.AddRange(seller, inactiveSeller);
            await db.SaveChangesAsync();
            productId = publicProduct.Id; secondId = secondProduct.Id; hiddenId = inactiveProduct.Id;
            var offer = ProductOffers.Create(productId, seller.Id, 1000, 3, 1, "magnification", "3.5x");
            var outOfStock = ProductOffers.Create(productId, seller.Id, 2000, 0, 1, "magnification", "4x");
            db.ProductOffers.AddRange(offer, outOfStock, ProductOffers.Create(productId, inactiveSeller.Id, 1, 5, 1),
                ProductOffers.Create(hiddenId, seller.Id, 1, 5, 1));
            var now = DateTime.UtcNow;
            var activeDiscount = Discount.Create("active", 10, true, now.AddDays(-1), now.AddDays(1), 1, 1);
            var inactiveDiscount = Discount.Create("inactive", 99, true, now.AddDays(-1), now.AddDays(1), 9, 1);
            inactiveDiscount.SetActive(false, 1);
            var linkDiscount = Discount.Create("inactive-link", 80, true, now.AddDays(-1), now.AddDays(1), 8, 1);
            db.Discounts.AddRange(activeDiscount, inactiveDiscount, linkDiscount);
            await db.SaveChangesAsync();
            var disabledLink = ProductOfferDiscount.Create(offer.Id, linkDiscount.Id, 1);
            disabledLink.SetActive(false, 1);
            db.Set<ProductOfferDiscount>().AddRange(ProductOfferDiscount.Create(offer.Id, activeDiscount.Id, 1),
                ProductOfferDiscount.Create(offer.Id, inactiveDiscount.Id, 1), disabledLink);
            db.SeoSettings.Add(SeoSetting.Create("products", "prefix", "public-seo-title", "English title",
                "description", "description", null, null, null, null, true, true, 1, "private-admin-note", 1));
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
        Assert.Equal(new[] { "compare_products", "get_article", "get_faq", "get_page_metadata", "get_product_availability", "get_product_details", "get_product_specifications", "get_store_info", "list_brands", "list_categories", "list_public_offers", "list_shipping_methods", "search_articles", "search_products" }, tools.Select(t => t.Name).Order().ToArray());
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
        var availability = await client.CallToolAsync("get_product_availability", new Dictionary<string, object?> { ["productId"] = productId }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, availability.IsError);
        var offerJson = JsonSerializer.Serialize(availability);
        Assert.Contains("3.5x", offerJson);
        Assert.Contains("4x", offerJson);
        Assert.Contains("toman", offerJson);
        Assert.DoesNotContain("private@example.test", offerJson);
        Assert.DoesNotContain("inactive-supplier", offerJson);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            var page = await sender.Send(new GetPublicAvailability(productId, 0, 20));
            Assert.Equal(2, page.Items.Count);
            var priced = page.Items.Single(x => x.VariantValue == "3.5x");
            Assert.Equal(900m, priced.FinalPrice);
            Assert.Equal(1000m, priced.BasePrice);
            Assert.True(priced.InStock);
            Assert.False(page.Items.Single(x => x.VariantValue == "4x").InStock);
            var publicOffers = await sender.Send(new ListPublicOffers(0, 20));
            Assert.Single(publicOffers.Items);
            Assert.Equal("not_found", (await sender.Send(new GetPublicAvailability(hiddenId, 0, 20))).Error);
            var compared = await sender.Send(new ComparePublicProducts([productId, secondId]));
            Assert.Equal(2, compared.Items.Count);
            Assert.True(compared.Items.Single(x => x.Id == productId).InStock);
            Assert.False(compared.Items.Single(x => x.Id == secondId).InStock);
            Assert.Equal("not_found", (await sender.Send(new ComparePublicProducts([productId, hiddenId]))).Error);
            Assert.Equal("invalid_request", (await sender.Send(new ComparePublicProducts([productId, productId]))).Error);
        }
        var metadata = await client.CallToolAsync("get_page_metadata", new Dictionary<string, object?> { ["path"] = "products" }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, metadata.IsError);
        Assert.Contains("public-seo-title", JsonSerializer.Serialize(metadata));
        Assert.DoesNotContain("private-admin-note", JsonSerializer.Serialize(metadata));
        var unsafePath = await client.CallToolAsync("get_page_metadata", new Dictionary<string, object?> { ["path"] = "products/../admin" }, cancellationToken: timeout.Token);
        Assert.Contains("invalid_request", JsonSerializer.Serialize(unsafePath));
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
