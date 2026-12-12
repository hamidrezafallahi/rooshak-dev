using System.Net;
using Api.AgentInterface;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
    public void Foundation_tool_returns_only_constant_public_identity()
    {
        var info = FoundationTools.GetStoreInfo();
        Assert.Equal("Rooshak", info.Site);
        Assert.False(info.BusinessToolsEnabled);
    }
}
