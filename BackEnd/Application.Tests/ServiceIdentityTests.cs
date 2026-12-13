using Api.AgentInterface;
using Api.Security;
using Application.Common.Interfaces;
using Application.Capabilities.Admin;
using Domain.Entities;
using MediatR;
using Domain.Interfaces;
using Infrastructure.Repository;
using Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.ValueObjects;
using OnlineShop.Domain.Interfaces;
using OnlineShop.Infrastructure.Persistence;
using OnlineShop.Infrastructure.Repositories;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using Npgsql;
using OpenIddict.Abstractions;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Application.Tests;

public sealed class ServiceIdentityTests
{
    private static WebApplicationBuilder Builder(string environment = "Development")
    {
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        b.WebHost.UseTestServer();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ServiceIdentity:Enabled"] = "true",
            ["ServiceIdentity:Issuer"] = "https://localhost/api/service-identity/",
            ["AgentInterface:ServiceEnabled"] = "true",
            ["ConnectionStrings:ServiceIdentity"] = "Host=127.0.0.1;Database=rooshak_identity_ci;Username=fixture;Password=fixture"
        });
        return b;
    }

    [Theory]
    [InlineData("Development", false)]
    [InlineData("Production", false)]
    [InlineData("Production", true)]
    public void Identity_and_service_are_disabled_by_default(string environment, bool productionOptIn)
    {
        var b = Builder(environment);
        b.Configuration["AgentInterface:ProductionEnabled"] = productionOptIn.ToString();
        b.Configuration["ServiceIdentity:Enabled"] = "false";
        b.Configuration["AgentInterface:ServiceEnabled"] = "false";
        Assert.False(b.Services.AddServiceIdentity(b.Configuration, b.Environment));
        Assert.False(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        b.Configuration["AgentInterface:ServiceEnabled"] = "true";
        Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment));
    }

    [Theory]
    [InlineData("Production", null)]
    [InlineData("Production", "false")]
    [InlineData("Custom", "true")]
    public void Identity_activation_without_production_opt_in_or_in_custom_environment_is_rejected(string environment, string? optIn)
    {
        var b = Builder(environment);
        if (optIn is not null) b.Configuration["AgentInterface:ProductionEnabled"] = optIn;
        Assert.Contains("explicit Production activation", Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment)).Message);
    }

    [Fact]
    public void Production_opt_in_preserves_identity_database_issuer_and_certificate_guards()
    {
        var b = Builder(Environments.Production);
        b.Configuration["AgentInterface:ProductionEnabled"] = "true";
        var missing = Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment));
        Assert.Contains("Signing certificate path", missing.Message);
        using var certificates = new ProductionCertificates(b.Configuration);
        b.Configuration["ServiceIdentity:EncryptionCertificatePath"] = b.Configuration["ServiceIdentity:SigningCertificatePath"];
        var duplicate = Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment));
        Assert.Contains("certificates must differ", duplicate.Message);
        b.Configuration["ConnectionStrings:DefaultConnection"] = b.Configuration["ConnectionStrings:ServiceIdentity"];
        Assert.Contains("separate database", Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment)).Message);
        b.Configuration["ConnectionStrings:DefaultConnection"] = null;
        b.Configuration["ServiceIdentity:Issuer"] = "http://localhost/api/service-identity/";
        Assert.Contains("HTTPS issuer", Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment)).Message);
    }

    [Fact]
    public void Shared_database_and_invalid_issuer_are_rejected_in_development()
    {
        var b = Builder();
        b.Configuration["ConnectionStrings:DefaultConnection"] = b.Configuration["ConnectionStrings:ServiceIdentity"];
        Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment));
        b.Configuration["ConnectionStrings:DefaultConnection"] = null;
        b.Configuration["ServiceIdentity:Issuer"] = "http://localhost/api/service-identity/";
        Assert.Throws<InvalidOperationException>(() => b.Services.AddServiceIdentity(b.Configuration, b.Environment));
    }

    [Fact]
    public void Descriptor_requires_explicit_scope_resource_and_confidential_client()
    {
        const string resource = "https://localhost/mcp/service";
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var descriptor = ServiceClientProvisioning.CreateDescriptor("studio-fixture", secret, [ServiceIdentityPolicies.ReadScope], resource);
        Assert.Contains(OpenIddictConstants.Permissions.Prefixes.Resource + resource, descriptor.Permissions);
        Assert.Equal(OpenIddictConstants.ClientTypes.Confidential, descriptor.ClientType);
        Assert.Throws<InvalidOperationException>(() => ServiceClientProvisioning.CreateDescriptor("studio-fixture", secret, ["articles.delete"], resource));
        Assert.Throws<InvalidOperationException>(() => ServiceClientProvisioning.CreateDescriptor("studio-fixture", secret, [ServiceIdentityPolicies.ReadScope], "https://localhost/mcp/customer"));
        Assert.Throws<InvalidOperationException>(() => ServiceClientProvisioning.CreateDescriptor("customer-fixture", secret, [ServiceIdentityPolicies.ReadScope], resource));
    }

    private sealed class ProductionCertificates : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("rooshak-mcp-ci-").FullName;

        public ProductionCertificates(IConfiguration configuration)
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            foreach (var name in new[] { "Signing", "Encryption" })
            {
                using var rsa = RSA.Create(2048);
                var request = new CertificateRequest($"CN=rooshak-ci-{name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new X509KeyUsageExtension(
                    name == "Signing" ? X509KeyUsageFlags.DigitalSignature : X509KeyUsageFlags.KeyEncipherment, true));
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
                var path = Path.Combine(directory, name + ".pfx");
                File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
                configuration[$"ServiceIdentity:{name}CertificatePath"] = path;
                configuration[$"ServiceIdentity:{name}CertificatePassword"] = password;
            }
        }

        public void Dispose() => Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Actual_oauth_sdk_and_revocation_on_disposable_postgres()
    {
        // Mandatory in the dedicated CI; no silently skipped integration test.
        var connection = Environment.GetEnvironmentVariable("ROOSHAK_IDENTITY_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Run the isolated identity workflow with its disposable database.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Contains(parsed.Host, new[] { "127.0.0.1", "localhost" });
        Assert.Equal("rooshak_identity_ci", parsed.Database);
        // Exercise the real protected resource in isolated Production mode, with no live credentials.
        var b = Builder(Environments.Production);
        b.Configuration["AgentInterface:ProductionEnabled"] = "true";
        using var certificates = new ProductionCertificates(b.Configuration);
        b.Configuration["ConnectionStrings:ServiceIdentity"] = connection;
        b.Configuration["AgentInterface:Enabled"] = "true";
        b.Configuration["AgentInterface:PublicOrigin"] = "https://localhost/";
        var id = "studio-" + Guid.NewGuid().ToString("N");
        b.Configuration["ServiceIdentity:WorkloadMcpClients:" + id] = "true";
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        const string resource = "https://localhost/mcp/service";
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(64));
        b.Services.AddAuthentication("Bearer").AddJwtBearer(o =>
        {
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidIssuer = "human-test", ValidateAudience = true, ValidAudience = "human-test",
                ValidateIssuerSigningKey = true, IssuerSigningKey = key, ValidateLifetime = true
            };
        });
        Assert.True(b.Services.AddServiceIdentity(b.Configuration, b.Environment));
        Assert.True(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        AgentInterfaceHosting.UseTransportGuard(app);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapServiceIdentityEndpoints();
        AgentInterfaceHosting.MapPilot(app);
        app.MapGet("/human-admin", () => "human-only").RequireAuthorization(new AuthorizeAttribute { Roles = "Admin" });
        app.MapGet("/draft-probe", () => "draft-only").RequireAuthorization(ServiceIdentityPolicies.DraftPolicy);
        await app.StartAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            await manager.CreateAsync(ServiceClientProvisioning.CreateDescriptor(id, secret, [ServiceIdentityPolicies.ReadScope], resource));
        }
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        async Task<HttpResponseMessage> Exchange(string credential, string? target, string? scope = ServiceIdentityPolicies.ReadScope)
        {
            var fields = new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = id, ["client_secret"] = credential };
            if (target is not null) fields["resource"] = target;
            if (scope is not null) fields["scope"] = scope;
            return await http.PostAsync(ServiceIdentityHosting.TokenPath, new FormUrlEncodedContent(fields));
        }
        async Task<string> Token(string credential)
        {
            using var response = await Exchange(credential, resource);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(body.RootElement.TryGetProperty("refresh_token", out _));
            Assert.InRange(body.RootElement.GetProperty("expires_in").GetInt64(), 1L, 300L);
            var token = body.RootElement.GetProperty("access_token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));
            return token!;
        }
        async Task<HttpResponseMessage> Raw(string path, string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json");
            return await http.SendAsync(request);
        }
        async Task<HttpResponseMessage> Get(string path, string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await http.SendAsync(request);
        }
        using var metadata = await http.GetAsync(ServiceIdentityHosting.MetadataPath);
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        using var meta = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync());
        Assert.Equal(resource, meta.RootElement.GetProperty("resource").GetString());
        using var issuer = await http.GetAsync("/.well-known/oauth-authorization-server/api/service-identity/");
        Assert.Equal(HttpStatusCode.OK, issuer.StatusCode);
        using var issuerBody = JsonDocument.Parse(await issuer.Content.ReadAsStringAsync());
        Assert.Equal("https://localhost/api/service-identity/token", issuerBody.RootElement.GetProperty("token_endpoint").GetString());
        using var noToken = await Raw(ServiceIdentityHosting.McpPath, null);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Contains("resource_metadata", string.Join(",", noToken.Headers.WwwAuthenticate));
        using var noResource = await Exchange(secret, null);
        Assert.Equal(HttpStatusCode.BadRequest, noResource.StatusCode);
        using (var deniedBody = JsonDocument.Parse(await noResource.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invalid_target", deniedBody.RootElement.GetProperty("error").GetString());
            Assert.False(deniedBody.RootElement.TryGetProperty("access_token", out _));
        }
        using var wrongResource = await Exchange(secret, "https://localhost/mcp/customer");
        Assert.False(wrongResource.IsSuccessStatusCode);
        using var emptyResource = await Exchange(secret, "");
        Assert.False(emptyResource.IsSuccessStatusCode);
        // Repeated indicators must not be normalized into a single accepted target.
        using var repeatedResource = await http.PostAsync(ServiceIdentityHosting.TokenPath,
            new FormUrlEncodedContent(new KeyValuePair<string, string>[]
            {
                new("grant_type", "client_credentials"), new("client_id", id),
                new("client_secret", secret), new("scope", ServiceIdentityPolicies.ReadScope),
                new("resource", resource), new("resource", resource)
            }));
        Assert.False(repeatedResource.IsSuccessStatusCode);
        using var wrongSecret = await Exchange("wrong", resource);
        Assert.False(wrongSecret.IsSuccessStatusCode);
        using var noScope = await Exchange(secret, resource, null);
        Assert.False(noScope.IsSuccessStatusCode);
        using var wrongScope = await Exchange(secret, resource, ServiceIdentityPolicies.PublishScope);
        Assert.False(wrongScope.IsSuccessStatusCode);
        var token = await Token(secret);
        using var humanDenied = await Get("/human-admin", token);
        Assert.Equal(HttpStatusCode.Unauthorized, humanDenied.StatusCode);
        using var draftDenied = await Get("/draft-probe", token);
        Assert.Equal(HttpStatusCode.Forbidden, draftDenied.StatusCode);
        var human = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("human-test", "human-test",
            [new Claim(ClaimTypes.Role, "Admin")], expires: DateTime.UtcNow.AddMinutes(2),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256)));
        using var humanService = await Raw(ServiceIdentityHosting.McpPath, human);
        Assert.Equal(HttpStatusCode.Unauthorized, humanService.StatusCode);
        using var publicHttp = app.GetTestClient();
        // Public SDK discovery needs service dependencies for typed tool schemas, even when not invoked.
        // The existing McpFoundationTests exercises all fourteen with real repositories.
        using var serviceHttp = app.GetTestClient();
        serviceHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(resource), Name = "rooshak-identity-ci" }, serviceHttp), cancellationToken: timeout.Token);
        Assert.Equal("service_identity_health", Assert.Single(await client.ListToolsAsync(cancellationToken: timeout.Token)).Name);
        var health = await client.CallToolAsync("service_identity_health", new Dictionary<string, object?>(), cancellationToken: timeout.Token);
        Assert.NotEqual(true, health.IsError);
        Assert.Contains(id, JsonSerializer.Serialize(health));
        // With content enabled, the frozen profile replaces the temporary health tool.
        // The real read-only token must not discover draft or publish tools.
        b.Configuration["ContentIntegration:Enabled"] = "true";
        var contentTools = (await client.ListToolsAsync(cancellationToken: timeout.Token)).Select(x => x.Name).Order().ToArray();
        Assert.Equal(new[] { "content_health", "get_operation_status" }, contentTools);
        b.Configuration["ContentIntegration:Enabled"] = "false";
        using var customerAbsent = await Raw("/mcp/customer", token);
        Assert.Equal(HttpStatusCode.NotFound, customerAbsent.StatusCode);
        b.Configuration["ServiceIdentity:WorkloadMcpClients:" + id] = "false";
        using var removedMarker = await Raw(ServiceIdentityHosting.McpPath, token);
        Assert.Equal(HttpStatusCode.Forbidden, removedMarker.StatusCode);
        b.Configuration["ServiceIdentity:WorkloadMcpClients:" + id] = "true";
        var newSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
            var existing = (await manager.FindByClientIdAsync(id))!;
            await manager.UpdateAsync(existing, newSecret);
            await tokens.RevokeByApplicationIdAsync((await manager.GetIdAsync(existing))!);
        }
        using var oldSecret = await Exchange(secret, resource);
        Assert.False(oldSecret.IsSuccessStatusCode);
        using var oldToken = await Raw(ServiceIdentityHosting.McpPath, token);
        Assert.Equal(HttpStatusCode.Unauthorized, oldToken.StatusCode);
        var rotated = await Token(newSecret);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceIdentity:Provision:ClientId"] = id
            }).Build();
            await ServiceClientProvisioning.RunAsync("revoke", config, manager, tokens,
                scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("identity-ci"));
        }
        using var revokedExchange = await Exchange(newSecret, resource);
        Assert.False(revokedExchange.IsSuccessStatusCode);
        using var revokedToken = await Raw(ServiceIdentityHosting.McpPath, rotated);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedToken.StatusCode);
    }

    [Fact]
    public async Task Actual_oauth_seo_only_profile_uses_existing_reports_and_preserves_article_boundary()
    {
        var connection = Environment.GetEnvironmentVariable("ROOSHAK_IDENTITY_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Run the isolated identity workflow.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Contains(parsed.Host, new[] { "127.0.0.1", "localhost" });
        Assert.Equal("rooshak_identity_ci", parsed.Database);
        const string resource = "https://localhost/mcp/service";
        var id = "seo-" + Guid.NewGuid().ToString("N");
        var studio = "studio-" + Guid.NewGuid().ToString("N");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var b = Builder();
        b.Configuration["ConnectionStrings:ServiceIdentity"] = connection;
        b.Configuration["ContentIntegration:Enabled"] = "true";
        b.Configuration["SeoMcp:Enabled"] = "true";
        b.Configuration["SeoMcp:Clients:" + id] = "true";
        b.Configuration["ServiceIdentity:WorkloadMcpClients:" + id] = "true";
        b.Configuration["ServiceIdentity:WorkloadMcpClients:" + studio] = "true";
        b.Services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(id));
        b.Services.AddScoped<IBlogRepository, BlogRepository>();
        b.Services.AddScoped<IProductRepository, ProductRepository>();
        b.Services.AddScoped<IBrandRepository, BrandRepository>();
        b.Services.AddScoped<ICategoryRepository, CategoryRepository>();
        b.Services.AddSingleton<IHttpClientFactory>(new NeverNetwork());
        b.Services.AddScoped<ISeoOpsService, SeoOpsService>();
        Assert.True(b.Services.AddServiceIdentity(b.Configuration, b.Environment));
        Assert.True(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        AgentInterfaceHosting.UseTransportGuard(app);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapServiceIdentityEndpoints();
        AgentInterfaceHosting.MapPilot(app);
        await app.StartAsync();

        int publishedId, privateId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            // Even a persisted mixed grant must not produce a mixed profile token.
            await manager.CreateAsync(ServiceClientProvisioning.CreateDescriptor(id, secret,
                [ServiceIdentityPolicies.SeoScope, ServiceIdentityPolicies.ReadScope], resource));
            await manager.CreateAsync(ServiceClientProvisioning.CreateDescriptor(studio, secret,
                [ServiceIdentityPolicies.ReadScope, ServiceIdentityPolicies.DraftScope, ServiceIdentityPolicies.PublishScope,
                 ServiceIdentityPolicies.SeoScope], resource));
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Blog Article(string title, string slug) => Blog.Create(title, "intro",
                "<p>seo-visible-product seo-hidden-product <a href=\"/fa/blog/example\">link</a></p>",
                "end", "excerpt", "", "", "", "", "", "", "", "", "", slug, "", 1, 1);
            var published = Article("Published SEO", "seo-published-fixture");
            var inactive = Article("Private draft", "seo-private-fixture");
            inactive.SetActive(false, 1);
            var deleted = Article("Deleted article", "seo-deleted-fixture");
            deleted.Delete(1);
            db.Blogs.AddRange(published, inactive, deleted);
            db.Entry(published).Property(x => x.CreatedAt).CurrentValue = DateTime.UtcNow.AddDays(-120);
            var category = Category.Create("seo-category", "", "seo-category", "", false, true, null, 1);
            var visibleBrand = Brand.Create("seo-visible-brand", "", 1);
            var hiddenBrand = Brand.Create("seo-hidden-brand", "", 1);
            hiddenBrand.SetActive(false, 1);
            db.Categories.Add(category);
            db.Brands.AddRange(visibleBrand, hiddenBrand);
            await db.SaveChangesAsync();
            db.Products.AddRange(
                Product.Create("seo-visible-product", "", category.Id, visibleBrand.Id, new ProductDimensions(null, null, null, null), 1),
                Product.Create("seo-hidden-product", "", category.Id, hiddenBrand.Id, new ProductDimensions(null, null, null, null), 1));
            await db.SaveChangesAsync();
            publishedId = published.Id;
            privateId = inactive.Id;
            // Existing human REST semantics remain available to its trusted caller.
            var seo = scope.ServiceProvider.GetRequiredService<ISeoOpsService>();
            Assert.NotNull(await seo.SuggestInternalLinksAsync(privateId));
        }
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        async Task<HttpResponseMessage> Exchange(string client, string scopes) =>
            await http.PostAsync(ServiceIdentityHosting.TokenPath, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = client, ["client_secret"] = secret,
                ["scope"] = scopes, ["resource"] = resource
            }));
        async Task<string> Token(string client, string scopes)
        {
            using var response = await Exchange(client, scopes);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("access_token").GetString()!;
        }
        async Task<HttpResponseMessage> Raw(string token, string method = "tools/list", object? parameters = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ServiceIdentityHosting.McpPath);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), Encoding.UTF8, "application/json");
            return await http.SendAsync(request);
        }
        using var mixed = await Exchange(id, ServiceIdentityPolicies.SeoScope + " " + ServiceIdentityPolicies.ReadScope);
        Assert.False(mixed.IsSuccessStatusCode);
        using var unauthorizedSeo = await Exchange(studio, ServiceIdentityPolicies.SeoScope);
        Assert.False(unauthorizedSeo.IsSuccessStatusCode);
        var studioToken = await Token(studio, "articles.read articles.draft.write articles.publish");
        using var studioHttp = app.GetTestClient();
        studioHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studioToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var studioClient = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(resource), Name = "studio-fixture" }, studioHttp), cancellationToken: timeout.Token);
        Assert.Equal(new[] { "content_health", "create_article_draft", "get_operation_status", "publish_article" },
            (await studioClient.ListToolsAsync(cancellationToken: timeout.Token)).Select(x => x.Name).Order().ToArray());
        using (var denied = await Raw(studioToken, "tools/call", new { name = "get_admin_seo_inventory", arguments = new { } }))
        {
            var body = await denied.Content.ReadAsStringAsync();
            Assert.True(!denied.IsSuccessStatusCode || body.Contains("error", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("stored_seo_inventory", body);
        }
        var token = await Token(id, ServiceIdentityPolicies.SeoScope);
        using var seoHttp = app.GetTestClient();
        seoHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(resource), Name = "seo-fixture" }, seoHttp), cancellationToken: timeout.Token);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal(new[] { "audit_article_metadata", "get_admin_seo_inventory", "list_article_refresh_candidates", "suggest_article_internal_links" },
            tools.Select(t => t.Name).Order().ToArray());
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint == true));
        async Task<string> Call(string name, Dictionary<string, object?> args, bool error = false)
        {
            var result = await client.CallToolAsync(name, args, cancellationToken: timeout.Token);
            Assert.Equal(error, result.IsError == true);
            return JsonSerializer.Serialize(result);
        }
        var summary = await Call("get_admin_seo_inventory", new());
        Assert.Contains("stored_seo_inventory", summary);
        Assert.Contains("not_supported", summary);
        Assert.Contains("\"activeBlogs\":1", summary);
        Assert.Contains("\"inactiveBlogs\":1", summary);
        Assert.Contains("\"staleBlogCount\":1", summary);
        Assert.DoesNotContain("seo-private-fixture", summary);
        Assert.DoesNotContain("recentInactiveDrafts", summary, StringComparison.OrdinalIgnoreCase);
        var audit = await Call("audit_article_metadata", new());
        Assert.Contains("seo-published-fixture", audit);
        Assert.DoesNotContain("seo-private-fixture", audit);
        Assert.DoesNotContain("seo-deleted-fixture", audit);
        var refresh = await Call("list_article_refresh_candidates", new());
        Assert.Contains("seo-published-fixture", refresh);
        Assert.DoesNotContain("seo-private-fixture", refresh);
        var links = await Call("suggest_article_internal_links", new() { ["blogId"] = publishedId });
        Assert.Contains("seo-visible-product", links);
        Assert.DoesNotContain("seo-hidden-product", links);
        Assert.Contains("not_found", await Call("suggest_article_internal_links", new() { ["blogId"] = privateId }, true));
        Assert.Contains("invalid_input", await Call("audit_article_metadata", new() { ["take"] = 31 }, true));
        Assert.Contains("invalid_input", await Call("list_article_refresh_candidates", new() { ["staleDays"] = 0 }, true));
        using (var denied = await Raw(token, "tools/call", new { name = "publish_article", arguments = new { } }))
        {
            var body = await denied.Content.ReadAsStringAsync();
            Assert.True(!denied.IsSuccessStatusCode || body.Contains("error", StringComparison.OrdinalIgnoreCase));
        }
        b.Configuration["SeoMcp:Enabled"] = "false";
        using (var disabled = await Raw(token))
            Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
        b.Configuration["SeoMcp:Enabled"] = "true";
        b.Configuration["SeoMcp:Clients:" + id] = "false";
        using (var unlisted = await Raw(token))
            Assert.Equal(HttpStatusCode.Forbidden, unlisted.StatusCode);
        b.Configuration["SeoMcp:Clients:" + id] = "true";
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var existing = (await manager.FindByClientIdAsync(id))!;
            var descriptor = new OpenIddictApplicationDescriptor();
            await manager.PopulateAsync(descriptor, existing);
            Assert.True(descriptor.Permissions.Remove(OpenIddictConstants.Permissions.Prefixes.Scope + ServiceIdentityPolicies.SeoScope));
            await manager.UpdateAsync(existing, descriptor);
        }
        using var revoked = await Raw(token);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(3, await db.Blogs.IgnoreQueryFilters().CountAsync());
            Assert.False((await db.Blogs.FindAsync(privateId))!.IsActive);
        }
    }

    private sealed class NeverNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("SEO MCP must not perform remote probes.");
    }

    [Fact]
    public async Task Actual_oauth_admin_read_profiles_are_separate_and_use_bounded_domain_reports()
    {
        var connection = Environment.GetEnvironmentVariable("ROOSHAK_IDENTITY_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Run the isolated identity workflow.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Contains(parsed.Host, new[] { "127.0.0.1", "localhost" });
        Assert.Equal("rooshak_identity_ci", parsed.Database);
        const string resource = "https://localhost/mcp/service";
        var id = "admin-reports-" + Guid.NewGuid().ToString("N");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var b = Builder();
        b.Configuration["ConnectionStrings:ServiceIdentity"] = connection;
        b.Configuration["ContentIntegration:Enabled"] = "true";
        b.Configuration["AdminMcp:Enabled"] = "true";
        b.Configuration["ServiceIdentity:WorkloadMcpClients:" + id] = "true";
        foreach (var scope in ServiceIdentityPolicies.AdminScopes)
            b.Configuration["AdminMcp:Clients:" + id + ":" + scope] = "true";
        b.Services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(id));
        b.Services.AddScoped<IProductRepository, ProductRepository>();
        b.Services.AddScoped<IProductOfferRepository, ProductOfferRepository>();
        b.Services.AddScoped<IDiscountRepository, DiscountRepository>();
        b.Services.AddScoped<IOrderRepository, OrderRepository>();
        b.Services.AddMediatR(o =>
        {
            o.TypeEvaluator = type => type == typeof(AdminReadHandler);
            o.RegisterServicesFromAssemblyContaining<AdminReadHandler>();
        });
        Assert.True(b.Services.AddServiceIdentity(b.Configuration, b.Environment));
        Assert.True(AgentInterfaceHosting.AddPilot(b.Services, b.Configuration, b.Environment));
        await using var app = b.Build();
        AgentInterfaceHosting.UseTransportGuard(app);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapServiceIdentityEndpoints();
        AgentInterfaceHosting.MapPilot(app);
        await app.StartAsync();

        int inactiveId, lowOfferId, deletedOfferId, discountId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            // A mixed persisted grant is deliberately provisioned; token issuance must still isolate profiles.
            await manager.CreateAsync(ServiceClientProvisioning.CreateDescriptor(id, secret,
                [..ServiceIdentityPolicies.AdminScopes, ServiceIdentityPolicies.ReadScope,
                 ServiceIdentityPolicies.DraftScope, ServiceIdentityPolicies.PublishScope], resource));
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var category = Category.Create("admin-category", "", "admin-category", "", false, true, null, 1);
            var brand = Brand.Create("admin-brand", "", 1);
            var supplier = User.Create("private-supplier-name", "private-supplier@example.test", "09000000016", "private-supplier-description");
            db.Categories.Add(category);
            db.Brands.Add(brand);
            db.Users.Add(supplier);
            await db.SaveChangesAsync();
            var active = Product.Create("admin-active-fixture", "", category.Id, brand.Id, new ProductDimensions(null, null, null, null), 1);
            var inactive = Product.Create("admin-inactive-fixture", "", category.Id, brand.Id, new ProductDimensions(null, null, null, null), 1);
            inactive.SetActive(false, 1);
            var deleted = Product.Create("admin-deleted-fixture", "", category.Id, brand.Id, new ProductDimensions(null, null, null, null), 1);
            deleted.Delete(1);
            db.Products.AddRange(active, inactive, deleted);
            await db.SaveChangesAsync();
            inactiveId = inactive.Id;
            var low = ProductOffers.Create(active.Id, supplier.Id, 1000, 2, 1, "size", "small");
            var high = ProductOffers.Create(active.Id, supplier.Id, 2000, 50, 1, "size", "large");
            var deletedOffer = ProductOffers.Create(active.Id, supplier.Id, 4000, 0, 1, "size", "deleted");
            deletedOffer.Delete(1);
            db.ProductOffers.AddRange(low, high, deletedOffer);
            var now = DateTime.UtcNow;
            var discount = Discount.Create("admin-discount-active", 10, true, now.AddDays(-1), now.AddDays(1), 1, 1);
            var inactiveDiscount = Discount.Create("admin-discount-inactive", 90, true, now.AddDays(-1), now.AddDays(1), 9, 1);
            inactiveDiscount.SetActive(false, 1);
            var deletedDiscount = Discount.Create("admin-discount-deleted", 99, true, now.AddDays(-1), now.AddDays(1), 10, 1);
            deletedDiscount.Delete(1);
            db.Discounts.AddRange(discount, inactiveDiscount, deletedDiscount);
            await db.SaveChangesAsync();
            lowOfferId = low.Id; deletedOfferId = deletedOffer.Id; discountId = discount.Id;
            db.Set<ProductOfferDiscount>().AddRange(ProductOfferDiscount.Create(low.Id, discount.Id, 1),
                ProductOfferDiscount.Create(low.Id, inactiveDiscount.Id, 1), ProductOfferDiscount.Create(low.Id, deletedDiscount.Id, 1));
            var pending = Order.Create(supplier.Id, 1, 1, 1, 0, 0, null);
            var cancelled = Order.Create(supplier.Id, 1, 1, 1, 0, 0, null);
            cancelled.Cancel(1);
            var old = Order.Create(supplier.Id, 1, 1, 1, 0, 0, null);
            var removed = Order.Create(supplier.Id, 1, 1, 1, 0, 0, null);
            removed.DeleteOrder(1);
            db.Orders.AddRange(pending, cancelled, old, removed);
            db.Entry(old).Property(o => o.OrderDate).CurrentValue = now.AddDays(-100);
            await db.SaveChangesAsync();
        }
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        async Task<HttpResponseMessage> Exchange(string scopes) => await http.PostAsync(ServiceIdentityHosting.TokenPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = id, ["client_secret"] = secret,
                ["scope"] = scopes, ["resource"] = resource
            }));
        async Task<string> Token(string scopes)
        {
            using var response = await Exchange(scopes);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("access_token").GetString()!;
        }
        async Task<HttpResponseMessage> Raw(string token, string method = "tools/list", object? parameters = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ServiceIdentityHosting.McpPath);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), Encoding.UTF8, "application/json");
            return await http.SendAsync(request);
        }
        using var mixed = await Exchange(ServiceIdentityPolicies.CatalogScope + " " + ServiceIdentityPolicies.PricingScope);
        Assert.False(mixed.IsSuccessStatusCode);
        using var mixedArticle = await Exchange(ServiceIdentityPolicies.CatalogScope + " articles.read");
        Assert.False(mixedArticle.IsSuccessStatusCode);
        b.Configuration["AdminMcp:Clients:" + id + ":" + ServiceIdentityPolicies.CatalogScope] = "false";
        using var noMarker = await Exchange(ServiceIdentityPolicies.CatalogScope);
        Assert.False(noMarker.IsSuccessStatusCode);
        b.Configuration["AdminMcp:Clients:" + id + ":" + ServiceIdentityPolicies.CatalogScope] = "true";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var studioToken = await Token("articles.read articles.draft.write articles.publish");
        using var studioHttp = app.GetTestClient();
        studioHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studioToken);
        await using var studio = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(resource), Name = "studio-admin-isolation" }, studioHttp), cancellationToken: timeout.Token);
        Assert.Equal(new[] { "content_health", "create_article_draft", "get_operation_status", "publish_article" },
            (await studio.ListToolsAsync(cancellationToken: timeout.Token)).Select(t => t.Name).Order().ToArray());

        var mapping = new Dictionary<string, string>
        {
            [ServiceIdentityPolicies.CatalogScope] = "list_admin_products",
            [ServiceIdentityPolicies.InventoryScope] = "list_admin_low_stock",
            [ServiceIdentityPolicies.PricingScope] = "get_admin_offer_price",
            [ServiceIdentityPolicies.DiscountsScope] = "list_admin_discounts",
            [ServiceIdentityPolicies.OrdersScope] = "get_admin_order_summary"
        };
        string? catalogToken = null;
        foreach (var (scope, tool) in mapping)
        {
            var token = await Token(scope);
            using var sdkHttp = app.GetTestClient();
            sdkHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(resource), Name = "admin-profile-fixture" }, sdkHttp), cancellationToken: timeout.Token);
            var discovered = Assert.Single(await client.ListToolsAsync(cancellationToken: timeout.Token));
            Assert.Equal(tool, discovered.Name);
            Assert.True(discovered.ProtocolTool.Annotations?.ReadOnlyHint == true);
            async Task<string> Call(Dictionary<string, object?> args, bool error = false)
            {
                var response = await client.CallToolAsync(tool, args, cancellationToken: timeout.Token);
                Assert.Equal(error, response.IsError == true);
                return JsonSerializer.Serialize(response);
            }
            switch (scope)
            {
                case ServiceIdentityPolicies.CatalogScope:
                    catalogToken = token;
                    var inactive = await Call(new() { ["inactiveOnly"] = true });
                    Assert.Contains("admin-inactive-fixture", inactive);
                    Assert.DoesNotContain("admin-active-fixture", inactive);
                    Assert.DoesNotContain("admin-deleted-fixture", inactive);
                    var page = await Call(new() { ["afterId"] = inactiveId - 1, ["take"] = 1 });
                    Assert.Contains("admin-inactive-fixture", page);
                    Assert.Contains("invalid_input", await Call(new() { ["take"] = 31 }, true));
                    break;
                case ServiceIdentityPolicies.InventoryScope:
                    var stock = await Call(new() { ["maxInventory"] = 5 });
                    Assert.Contains("small", stock);
                    Assert.DoesNotContain("large", stock);
                    Assert.DoesNotContain("deleted", stock);
                    Assert.DoesNotContain("basePrice", stock);
                    Assert.DoesNotContain("private-supplier", stock);
                    Assert.Contains("invalid_input", await Call(new() { ["maxInventory"] = -1 }, true));
                    break;
                case ServiceIdentityPolicies.PricingScope:
                    var price = await Call(new() { ["offerId"] = lowOfferId });
                    Assert.Contains("\"effectivePrice\":900", price);
                    Assert.Contains("\"appliedDiscountId\":" + discountId, price);
                    Assert.Contains("toman", price);
                    Assert.DoesNotContain("inventory", price);
                    Assert.Contains("not_found", await Call(new() { ["offerId"] = deletedOfferId }, true));
                    break;
                case ServiceIdentityPolicies.DiscountsScope:
                    var discounts = await Call(new());
                    Assert.Contains("admin-discount-active", discounts);
                    Assert.Contains("admin-discount-inactive", discounts);
                    Assert.DoesNotContain("admin-discount-deleted", discounts);
                    break;
                case ServiceIdentityPolicies.OrdersScope:
                    var orders = await Call(new() { ["days"] = 30 });
                    Assert.Contains("\"status\":\"Pending\",\"count\":1", orders);
                    Assert.Contains("\"status\":\"Cancelled\",\"count\":1", orders);
                    Assert.DoesNotContain("userId", orders);
                    Assert.DoesNotContain("private-supplier", orders);
                    Assert.DoesNotContain("shippingAddress", orders);
                    Assert.DoesNotContain("payment", orders, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("invalid_input", await Call(new() { ["days"] = 91 }, true));
                    break;
            }
            var otherTool = mapping.Values.First(t => t != tool);
            using var cross = await Raw(token, "tools/call", new { name = otherTool, arguments = new { } });
            var crossBody = await cross.Content.ReadAsStringAsync();
            Assert.True(!cross.IsSuccessStatusCode || crossBody.Contains("error", StringComparison.OrdinalIgnoreCase));
            using var publish = await Raw(token, "tools/call", new { name = "publish_article", arguments = new { } });
            Assert.True(!publish.IsSuccessStatusCode || (await publish.Content.ReadAsStringAsync()).Contains("error", StringComparison.OrdinalIgnoreCase));
        }
        Assert.NotNull(catalogToken);
        b.Configuration["AdminMcp:Enabled"] = "false";
        using (var disabled = await Raw(catalogToken!))
            Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
        b.Configuration["AdminMcp:Enabled"] = "true";
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var existing = (await manager.FindByClientIdAsync(id))!;
            var descriptor = new OpenIddictApplicationDescriptor();
            await manager.PopulateAsync(descriptor, existing);
            Assert.True(descriptor.Permissions.Remove(OpenIddictConstants.Permissions.Prefixes.Scope + ServiceIdentityPolicies.CatalogScope));
            await manager.UpdateAsync(existing, descriptor);
        }
        using var revoked = await Raw(catalogToken!);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var offer = await db.ProductOffers.FindAsync(lowOfferId);
            Assert.Equal(1000m, offer!.BasePrice);
            Assert.Equal(2, offer.Inventory);
            Assert.False((await db.Products.FindAsync(inactiveId))!.IsActive);
            Assert.Equal(4, await db.Orders.IgnoreQueryFilters().CountAsync());
        }
    }
}
