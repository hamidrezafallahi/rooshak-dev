using Api.AgentInterface;
using Api.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using Npgsql;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;
using OpenIddict.Abstractions;
using System.Net;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Application.Tests;

public sealed class CustomerOAuthTests
{
    private const string Resource = "https://localhost/mcp/customer";
    private const string WorkloadResource = "https://localhost/mcp/service";
    private const string Redirect = "https://client.example.test/callback";
    private const string Scope = "customer.profile.read";
    private const string Key = "synthetic-customer-oauth-hmac-key-long-enough-for-hmac-sha512-and-test-only";

    [Fact]
    public void Descriptor_is_public_pkce_and_has_no_service_or_write_permissions()
    {
        var descriptor = CustomerOAuth.CreateDescriptor("customer-client-fixture", Redirect, [Scope], Resource);
        Assert.Equal(ClientTypes.Public, descriptor.ClientType);
        Assert.Null(descriptor.ClientSecret);
        Assert.Contains(Requirements.Features.ProofKeyForCodeExchange, descriptor.Requirements);
        Assert.Contains(Permissions.GrantTypes.AuthorizationCode, descriptor.Permissions);
        Assert.DoesNotContain(Permissions.GrantTypes.ClientCredentials, descriptor.Permissions);
        Assert.Throws<InvalidOperationException>(() => CustomerOAuth.CreateDescriptor("workload-client", Redirect, [Scope], Resource));
        Assert.Throws<InvalidOperationException>(() => CustomerOAuth.CreateDescriptor("customer-client-fixture", Redirect, ["articles.publish"], Resource));
        Assert.Throws<InvalidOperationException>(() => CustomerOAuth.CreateDescriptor("customer-client-fixture", "http://example.test/callback", [Scope], Resource));
        Assert.Throws<InvalidOperationException>(() => ServiceClientProvisioning.CreateDescriptor("customer-client-fixture", new string('a', 43), [ServiceIdentityPolicies.ReadScope], WorkloadResource));
    }

    [Fact]
    public async Task Actual_code_exchange_customer_consent_and_revocation_are_bound_to_actor_client_and_resource()
    {
        var connection = Environment.GetEnvironmentVariable("ROOSHAK_IDENTITY_TEST_CONNECTION") ?? throw new InvalidOperationException("Run the isolated identity CI database.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Contains(parsed.Host, new[] { "127.0.0.1", "localhost" });
        Assert.Equal("rooshak_identity_ci", parsed.Database);
        var suffix = Guid.NewGuid().ToString("N");
        var clientId = "customer-client-" + suffix;
        var otherClient = "customer-client-other-" + suffix;
        var machine = "machine-" + suffix;
        var machineSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        // Unique numeric synthetic subjects in this disposable shared identity store.
        var userId = RandomNumberGenerator.GetInt32(100000, int.MaxValue - 10);
        var otherId = userId + 1;
        var staffId = userId + 2;
        var disabledId = userId + 3;
        var users = DispatchProxy.Create<IUserRepository, UsersProxy>();
        var proxy = (UsersProxy)(object)users;
        User Make(int id, int role, bool active)
        {
            var user = User.Create("fixture", id + "@example.test", "09000000008", "");
            typeof(BaseEntity).GetProperty(nameof(BaseEntity.Id))!.SetValue(user, id);
            user.SetRole(new Role { Id = role, RoleName = "fixture" }, id);
            user.SetActive(active, id);
            return user;
        }
        proxy.Rows[userId] = Make(userId, 6, true);
        proxy.Rows[otherId] = Make(otherId, 6, true);
        proxy.Rows[staffId] = Make(staffId, 2, true);
        proxy.Rows[disabledId] = Make(disabledId, 6, false);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ServiceIdentity:Enabled"] = "true",
            ["ServiceIdentity:Issuer"] = "https://localhost/api/service-identity/",
            ["ConnectionStrings:ServiceIdentity"] = connection,
            ["AgentInterface:ServiceEnabled"] = "true",
            ["AgentInterface:CustomerEnabled"] = "true",
            ["CustomerOAuth:ConsentOrigin"] = "https://store.example.test/",
            [$"CustomerOAuth:Clients:{clientId}"] = "true",
            [$"CustomerOAuth:Clients:{otherClient}"] = "true",
            [$"ServiceIdentity:WorkloadMcpClients:{machine}"] = "true",
            ["Jwt:Key"] = Key, ["Jwt:Issuer"] = "human-test", ["Jwt:Audience"] = "human-test"
        });
        builder.Services.AddSingleton(users);
        builder.Services.AddAuthentication("Bearer").AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true,
                ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero,
                ValidIssuer = "human-test", ValidAudience = "human-test",
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key))
            };
        });
        Assert.True(builder.Services.AddServiceIdentity(builder.Configuration, builder.Environment));
        Assert.True(AgentInterfaceHosting.AddPilot(builder.Services, builder.Configuration, builder.Environment));
        await using var app = builder.Build();
        AgentInterfaceHosting.UseTransportGuard(app);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapServiceIdentityEndpoints();
        AgentInterfaceHosting.MapPilot(app);
        await app.StartAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            await applications.CreateAsync(CustomerOAuth.CreateDescriptor(clientId, Redirect, [Scope], Resource));
            await applications.CreateAsync(CustomerOAuth.CreateDescriptor(otherClient, Redirect, [Scope, "customer.addresses.read", "customer.orders.read", "customer.cart.read", "customer.cart.write"], Resource));
            await applications.CreateAsync(ServiceClientProvisioning.CreateDescriptor(machine, machineSecret, [ServiceIdentityPolicies.ReadScope], WorkloadResource));
        }
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        string Human(int id) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("human-test", "human-test",
            [new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim(ClaimTypes.Role, "Customer")],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256)));
        var human = Human(userId);
        var otherHuman = Human(otherId);
        string RandomUrl() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var verifier = RandomUrl();
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        Dictionary<string, string> Fields(string? resource = Resource, string method = "S256", string? scope = Scope, string? redirect = Redirect, string? client = null) =>
            new()
            {
                ["client_id"] = client ?? clientId, ["redirect_uri"] = redirect!, ["response_type"] = "code",
                ["response_mode"] = "query", ["scope"] = scope!, ["state"] = RandomUrl(),
                ["code_challenge"] = challenge, ["code_challenge_method"] = method, ["resource"] = resource!
            };
        async Task<HttpResponseMessage> Approve(Dictionary<string, string> fields, string? bearer, string decision = "approve")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, CustomerOAuth.AuthorizePath);
            request.Content = new FormUrlEncodedContent(fields.Concat(new[] { new KeyValuePair<string,string>("decision", decision) }));
            if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await http.SendAsync(request);
        }
        async Task<HttpResponseMessage> Exchange(string code, string proof, string resource = Resource, string? client = null)
        {
            return await http.PostAsync(ServiceIdentityHosting.TokenPath, new FormUrlEncodedContent(new Dictionary<string,string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = client ?? clientId, ["code"] = code,
                ["code_verifier"] = proof, ["redirect_uri"] = Redirect, ["resource"] = resource
            }));
        }
        async Task<HttpResponseMessage> Raw(string path, string? token, string method = "tools/list", string args = "")
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, path);
            req.Headers.Accept.ParseAdd("application/json, text/event-stream");
            req.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\"" + args + "}", Encoding.UTF8, "application/json");
            return await http.SendAsync(req);
        }
        async Task<HttpResponseMessage> HumanRequest(HttpMethod method, string path, string token)
        {
            using var req = new HttpRequestMessage(method, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await http.SendAsync(req);
        }
        static string? QueryValue(HttpResponseMessage response, string name) =>
            response.Headers.Location == null ? null :
                Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(response.Headers.Location.Query).TryGetValue(name, out var value) ? value.ToString() : null;
        async Task<string> Code(string? client = null, string scopes = Scope, string? bearer = null)
        {
            var fields = Fields(scope: scopes, client: client);
            using var consent = await Approve(fields, bearer ?? human);
            Assert.Equal(HttpStatusCode.Redirect, consent.StatusCode);
            Assert.Equal(fields["state"], QueryValue(consent, "state"));
            Assert.Equal(Redirect, consent.Headers.Location!.GetLeftPart(UriPartial.Path));
            return Assert.IsType<string>(QueryValue(consent, "code"));
        }
        async Task<string> Token(string code, string? client = null)
        {
            using var response = await Exchange(code, verifier, client: client);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(json.RootElement.TryGetProperty("refresh_token", out _));
            return json.RootElement.GetProperty("access_token").GetString()!;
        }

        using var metadata = await http.GetAsync(CustomerOAuth.MetadataPath);
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        Assert.Contains(Resource, await metadata.Content.ReadAsStringAsync());
        using var anonymous = await Raw(CustomerOAuth.McpPath, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains(CustomerOAuth.MetadataPath, string.Join(",", anonymous.Headers.WwwAuthenticate));
        using var humanDenied = await Raw(CustomerOAuth.McpPath, human);
        Assert.False(humanDenied.IsSuccessStatusCode);
        var startFields = Fields();
        using var begin = await http.GetAsync(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(CustomerOAuth.AuthorizePath, startFields!));
        Assert.Equal(HttpStatusCode.Redirect, begin.StatusCode);
        Assert.Equal("https://store.example.test/auth/agent-consent", begin.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Null(QueryValue(begin, "code"));
        Assert.Equal(startFields["state"], QueryValue(begin, "state"));
        // A request rejected by our local state bounds must write the actual 400
        // result, not silently return 200 from a discarded IResult.
        var shortState = Fields();
        shortState["state"] = "short";
        using var rejectedBegin = await http.GetAsync(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(CustomerOAuth.AuthorizePath, shortState!));
        Assert.Equal(HttpStatusCode.BadRequest, rejectedBegin.StatusCode);
        Assert.Null(rejectedBegin.Headers.Location);
        Assert.Contains("invalid_request", await rejectedBegin.Content.ReadAsStringAsync());
        using var noHuman = await Approve(Fields(), null);
        Assert.Null(QueryValue(noHuman, "code"));
        foreach (var actor in new[] { Human(staffId), Human(disabledId) })
        {
            using var denied = await Approve(Fields(), actor);
            Assert.Null(QueryValue(denied, "code"));
        }
        using var deniedByOwner = await Approve(Fields(), human, "deny");
        Assert.Equal("access_denied", QueryValue(deniedByOwner, "error"));
        foreach (var invalid in new[] { Fields(method: "plain"), Fields(resource: WorkloadResource), Fields(scope: "articles.publish"),
            Fields(redirect: "https://attacker.example.test/callback"), Fields(client: machine) })
        {
            using var denied = await Approve(invalid, human);
            Assert.Null(QueryValue(denied, "code"));
            Assert.NotEqual("attacker.example.test", denied.Headers.Location?.Host);
        }
        var missingProof = Fields();
        missingProof.Remove("code_challenge");
        missingProof.Remove("code_challenge_method");
        using var deniedPkce = await Approve(missingProof, human);
        Assert.Null(QueryValue(deniedPkce, "code"));
        using var badProof = await Exchange(await Code(), RandomUrl());
        Assert.False(badProof.IsSuccessStatusCode);
        using var wrongResource = await Exchange(await Code(), verifier, WorkloadResource);
        Assert.False(wrongResource.IsSuccessStatusCode);
        using var wrongClient = await Exchange(await Code(), verifier, client: otherClient);
        Assert.False(wrongClient.IsSuccessStatusCode);

        using var machineResponse = await http.PostAsync(ServiceIdentityHosting.TokenPath, new FormUrlEncodedContent(new Dictionary<string,string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = machine, ["client_secret"] = machineSecret,
            ["scope"] = ServiceIdentityPolicies.ReadScope, ["resource"] = WorkloadResource
        }));
        Assert.Equal(HttpStatusCode.OK, machineResponse.StatusCode);
        using var machineJson = JsonDocument.Parse(await machineResponse.Content.ReadAsStringAsync());
        var machineToken = machineJson.RootElement.GetProperty("access_token").GetString()!;
        using var machineDenied = await Raw(CustomerOAuth.McpPath, machineToken);
        Assert.False(machineDenied.IsSuccessStatusCode);

        var code = await Code();
        var token = await Token(code);
        using var workloadDenied = await Raw("/mcp/service", token);
        Assert.False(workloadDenied.IsSuccessStatusCode);
        using var humanRouteDenied = await HumanRequest(HttpMethod.Get, "/api/customer-oauth/grants", token);
        Assert.False(humanRouteDenied.IsSuccessStatusCode);
        using var delegatedHttp = app.GetTestClient();
        delegatedHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(Resource), Name = "customer-test" }, delegatedHttp));
        Assert.Equal("customer_health", Assert.Single(await mcp.ListToolsAsync()).Name);
        var health = await mcp.CallToolAsync("customer_health", new Dictionary<string, object?>());
        Assert.NotEqual(true, health.IsError);
        var serialized = JsonSerializer.Serialize(health);
        Assert.Contains(Scope, serialized);
        Assert.Contains(clientId, serialized);
        Assert.DoesNotContain(userId.ToString(), serialized);
        Assert.DoesNotContain("userId", (await mcp.ListToolsAsync()).Single().ProtocolTool.InputSchema.GetRawText());
        using var replay = await Exchange(code, verifier);
        Assert.False(replay.IsSuccessStatusCode);
        // Missing resource must not be inferred at the authorization or token endpoints.
        var missing = Fields();
        missing.Remove("resource");
        using var missingBegin = await http.GetAsync(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(CustomerOAuth.AuthorizePath, missing!));
        Assert.Null(QueryValue(missingBegin, "code"));
        Assert.False(missingBegin.Headers.Location?.GetLeftPart(UriPartial.Path) == "https://store.example.test/auth/agent-consent");
        using var missingConsent = await Approve(missing, human);
        Assert.Null(QueryValue(missingConsent, "code"));
        using var missingToken = await http.PostAsync(ServiceIdentityHosting.TokenPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = await Code(),
            ["code_verifier"] = verifier, ["redirect_uri"] = Redirect
        }));
        Assert.False(missingToken.IsSuccessStatusCode);

        // Independent customer subjects and grants. Revoking another customer's grant must fail.
        var secondToken = await Token(await Code(otherClient, Scope, otherHuman), otherClient);
        using var firstList = await HumanRequest(HttpMethod.Get, "/api/customer-oauth/grants", human);
        Assert.Equal(HttpStatusCode.OK, firstList.StatusCode);
        using var firstJson = JsonDocument.Parse(await firstList.Content.ReadAsStringAsync());
        var firstGrant = firstJson.RootElement.GetProperty("items").EnumerateArray()
            .First(x => x.GetProperty("clientId").GetString() == clientId).GetProperty("id").GetString()!;
        using var otherList = await HumanRequest(HttpMethod.Get, "/api/customer-oauth/grants", otherHuman);
        Assert.Equal(HttpStatusCode.OK, otherList.StatusCode);
        using var otherJson = JsonDocument.Parse(await otherList.Content.ReadAsStringAsync());
        Assert.DoesNotContain(otherJson.RootElement.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetString() == firstGrant);
        using var forbiddenRevoke = await HumanRequest(HttpMethod.Post, "/api/customer-oauth/grants/" + firstGrant + "/revoke", otherHuman);
        Assert.Equal(HttpStatusCode.NotFound, forbiddenRevoke.StatusCode);
        using var revoke = await HumanRequest(HttpMethod.Post, "/api/customer-oauth/grants/revoke-all", human);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        using var revoked = await Raw(CustomerOAuth.McpPath, token);
        Assert.False(revoked.IsSuccessStatusCode);
        using var otherStillValid = await Raw(CustomerOAuth.McpPath, secondToken);
        Assert.True(otherStillValid.IsSuccessStatusCode);
        proxy.Rows[otherId].SetActive(false, otherId);
        using var disabled = await Raw(CustomerOAuth.McpPath, secondToken);
        Assert.False(disabled.IsSuccessStatusCode);
        proxy.Rows[otherId].SetActive(true, otherId);
        app.Configuration[$"CustomerOAuth:Clients:{otherClient}"] = "false";
        using var removed = await Raw(CustomerOAuth.McpPath, secondToken);
        Assert.False(removed.IsSuccessStatusCode);
    }

    public class UsersProxy : DispatchProxy
    {
        public Dictionary<int, User> Rows { get; } = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(IUserRepository.GetByIdAsync)
                ? Task.FromResult(Rows.GetValueOrDefault((int)args![0]!))
                : throw new NotSupportedException(method?.Name);
    }
}
