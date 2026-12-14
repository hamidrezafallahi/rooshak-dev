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
using Application.Capabilities.Customer;
using MediatR;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Infrastructure.Persistence;
using OnlineShop.Infrastructure.Repositories;
using OnlineShop.Infrastructure.Persistence.Repositories;
using Infrastructure.Repository;
using Infrastructure.Services.payment;
using OnlineShop.Domain.ValueObjects;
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
        User Make(int id, bool active)
        {
            var user = User.Create("fixture-" + id, id + "@example.test", "09000000008", "");
            typeof(BaseEntity).GetProperty(nameof(BaseEntity.Id))!.SetValue(user, id);
            user.ChangePassword("never-return-password-hash-fixture", id);
            user.SetActive(active, id);
            return user;
        }
        var databaseName = Guid.NewGuid().ToString();
        int addressId, secondAddressId, otherAddressId, deletedAddressId, inactiveAddressId, orderId, otherOrderId, deletedOrderId;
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
        builder.Services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(databaseName));
        builder.Services.AddScoped<IUserRepository, UserRepository>();
        builder.Services.AddScoped<IUserAddressRepository, UserAddressRepository>();
        builder.Services.AddScoped<IOrderRepository, OrderRepository>();
        builder.Services.AddScoped<IOrderItemRepository, OrderItemRepository>();
        // Register actual cart/approval services for SDK tool schema and denied HTTP endpoint tests.
        // No relational operation is invoked in this InMemory identity fixture.
        builder.Services.AddScoped<ICartRepository, CartRepository>();
        builder.Services.AddScoped<ICartItemRepository, CartItemRepository>();
        builder.Services.AddScoped<IProductOfferRepository, ProductOfferRepository>();
        builder.Services.AddScoped<IDiscountCodeRepository, DiscountCodeRepository>();
        builder.Services.AddScoped<IShippingMethodRepository, ShippingMethodRepository>();
        builder.Services.AddScoped<IPaymentMethodRepository, PaymentMethodRepository>();
        builder.Services.AddScoped<ICheckoutOperationRepository, CheckoutOperationRepository>();
        builder.Services.AddScoped<ICustomerCartTransaction, CustomerCartTransaction>();
        builder.Services.AddScoped<CustomerCartHandler>();
        builder.Services.AddScoped<global::Application.Common.Interfaces.PaymentProviderResolver>();
        builder.Services.AddScoped<CustomerCheckoutHandler>();
        builder.Services.AddScoped<CustomerOrderCreation>();
        builder.Services.AddScoped<CustomerCheckoutApproval>();
        builder.Services.AddScoped<IPaymentRepository, PaymentRepository>();
        builder.Services.AddScoped<ManagedCheckoutPayment>();
        builder.Services.AddScoped<ManagedPaymentOrchestrator>();
        // Denied endpoint tests must never contact any gateway.
        builder.Services.AddSingleton(new ManagedZarinpalGateway(new HttpClient(new RejectGatewayHandler())));
        builder.Services.AddMediatR(o =>
        {
            o.TypeEvaluator = type => type == typeof(CustomerReadHandler);
            o.RegisterServicesFromAssemblyContaining<CustomerReadHandler>();
        });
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
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var customerRole = new Role { Id = 6, RoleName = "Customer" };
            var staffRole = new Role { Id = 2, RoleName = "Admin" };
            var first = Make(userId, true);
            var second = Make(otherId, true);
            var staff = Make(staffId, true);
            var disabledUser = Make(disabledId, false);
            first.SetRole(customerRole, userId);
            second.SetRole(customerRole, otherId);
            disabledUser.SetRole(customerRole, disabledId);
            staff.SetRole(staffRole, staffId);
            db.Users.AddRange(first, second, staff, disabledUser);
            await db.SaveChangesAsync();
            UserAddress Address(int owner, string label) =>
                UserAddress.Create(owner, label, "09000000008", "fixture-city", "fixture-state", "1234567890", label + "-street", owner);
            var own = Address(userId, "first-address");
            var secondOwn = Address(userId, "second-address");
            var foreign = Address(otherId, "foreign-address");
            var deleted = Address(userId, "deleted-address");
            deleted.Delete(userId);
            var inactive = Address(userId, "inactive-address");
            inactive.SetActive(false, userId);
            db.Addresses.AddRange(own, secondOwn, foreign, deleted, inactive);
            var shipping = ShippingMethod.Create("fixture-shipping", "", 2, 20, false, staffId);
            var payment = PaymentMethod.Create("fixture-payment", "fixture", false, "never-return-payment-config", 1, staffId);
            db.ShippingMethods.Add(shipping);
            db.PaymentMethod.Add(payment);
            var category = Category.Create("fixture", "", "fixture", "", false, true, null, staffId);
            var brand = Brand.Create("fixture-brand", "", staffId);
            db.Categories.Add(category); db.Brands.Add(brand);
            await db.SaveChangesAsync();
            addressId = own.Id; secondAddressId = secondOwn.Id; otherAddressId = foreign.Id;
            deletedAddressId = deleted.Id; inactiveAddressId = inactive.Id;
            var product = Product.Create("fixture-ordered-product", "fixture", category.Id, brand.Id, new ProductDimensions(null, null, null, null), staffId);
            db.Products.Add(product);
            await db.SaveChangesAsync();
            var offer = ProductOffers.Create(product.Id, staffId, 120, 10, staffId, "size", "small");
            db.ProductOffers.Add(offer);
            await db.SaveChangesAsync();
            // The own order deliberately references a foreign shipping address: orders.read must never disclose its PII.
            var order = Order.Create(userId, foreign.Id, shipping.Id, payment.Id, 20m, 5m, null);
            var foreignOrder = Order.Create(otherId, foreign.Id, shipping.Id, payment.Id, 20m, 0m, null);
            var removedOrder = Order.Create(userId, own.Id, shipping.Id, payment.Id, 20m, 0m, null);
            removedOrder.DeleteOrder(userId);
            db.Orders.AddRange(order, foreignOrder, removedOrder);
            await db.SaveChangesAsync();
            order.AddItem(offer, 2, userId);
            order.SetTrackingCode("first-tracking", staffId);
            foreignOrder.AddItem(offer, 1, otherId);
            foreignOrder.SetTrackingCode("foreign-tracking", staffId);
            await db.SaveChangesAsync();
            orderId = order.Id; otherOrderId = foreignOrder.Id; deletedOrderId = removedOrder.Id;
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            await applications.CreateAsync(CustomerOAuth.CreateDescriptor(clientId, Redirect, [Scope, "customer.addresses.read", "customer.orders.read"], Resource));
            await applications.CreateAsync(CustomerOAuth.CreateDescriptor(otherClient, Redirect, [Scope, "customer.addresses.read", "customer.orders.read", "customer.cart.read", "customer.cart.write", "customer.checkout.read", "customer.checkout.write"], Resource));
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
        Assert.Equal(new[] { "customer_health", "get_my_profile" }, (await mcp.ListToolsAsync()).Select(t => t.Name).Order().ToArray());
        var health = await mcp.CallToolAsync("customer_health", new Dictionary<string, object?>());
        Assert.NotEqual(true, health.IsError);
        var serialized = JsonSerializer.Serialize(health);
        Assert.Contains(Scope, serialized);
        Assert.Contains(clientId, serialized);
        Assert.DoesNotContain(userId.ToString(), serialized);
        var profile = await mcp.CallToolAsync("get_my_profile", new Dictionary<string, object?>());
        Assert.Contains("fixture-" + userId, JsonSerializer.Serialize(profile));
        Assert.DoesNotContain("never-return-password-hash-fixture", JsonSerializer.Serialize(profile));
        using var ungrantedAddress = await Raw(CustomerOAuth.McpPath, token, "tools/call",
            ",\"params\":{\"name\":\"get_my_address\",\"arguments\":{\"addressId\":" + addressId + "}}");
        Assert.DoesNotContain("first-address", await ungrantedAddress.Content.ReadAsStringAsync());

        var fullToken = await Token(await Code(scopes: Scope + " customer.addresses.read customer.orders.read"));
        using var fullHttp = app.GetTestClient();
        fullHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fullToken);
        await using var fullMcp = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(Resource), Name = "customer-reads" }, fullHttp));
        var all = await fullMcp.ListToolsAsync();
        Assert.Equal(new[] { "customer_health", "get_my_address", "get_my_order", "get_my_order_status", "get_my_profile", "list_my_addresses", "list_my_orders" }, all.Select(t => t.Name).Order().ToArray());
        Assert.All(all, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint == true));
        // Fresh transport after a broader token: tool discovery must follow the
        // current narrower grant, never a cached inventory from another connection.
        using (var reconnectedHttp = app.GetTestClient())
        {
            reconnectedHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await using var reconnected = await McpClient.CreateAsync(new HttpClientTransport(
                new() { Endpoint = new Uri(Resource), Name = "customer-reconnect" }, reconnectedHttp));
            Assert.Equal(new[] { "customer_health", "get_my_profile" },
                (await reconnected.ListToolsAsync()).Select(t => t.Name).Order().ToArray());
        }
        using (var adminDenied = await Raw(CustomerOAuth.McpPath, fullToken, "tools/call",
            ",\"params\":{\"name\":\"get_admin_order_summary\",\"arguments\":{}}"))
        {
            var body = await adminDenied.Content.ReadAsStringAsync();
            Assert.True(!adminDenied.IsSuccessStatusCode || body.Contains("error", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("admin-read-mcp-v1", body);
        }
        foreach (var t in all)
        {
            var schema = t.ProtocolTool.InputSchema.GetRawText();
            foreach (var forbidden in new[] { "userId", "customerId", "user_id", "customer_id", "accessor", "sender" })
                Assert.DoesNotContain(forbidden, schema, StringComparison.OrdinalIgnoreCase);
        }
        async Task<string> Call(string name, Dictionary<string, object?> args) =>
            JsonSerializer.Serialize(await fullMcp.CallToolAsync(name, args));
        var addressPage = await Call("list_my_addresses", new() { ["limit"] = 1 });
        Assert.Contains("first-address", addressPage);
        Assert.DoesNotContain("second-address", addressPage);
        Assert.Contains("second-address", await Call("list_my_addresses", new() { ["afterId"] = addressId }));
        var listed = await Call("list_my_addresses", new());
        Assert.DoesNotContain("foreign-address", listed);
        Assert.DoesNotContain("deleted-address", listed);
        Assert.DoesNotContain("inactive-address", listed);
        Assert.Contains("first-address-street", await Call("get_my_address", new() { ["addressId"] = addressId }));
        foreach (var foreignId in new[] { otherAddressId, deletedAddressId, inactiveAddressId, int.MaxValue })
            Assert.Contains("not_found", await Call("get_my_address", new() { ["addressId"] = foreignId }));
        Assert.Contains("invalid_request", await Call("list_my_addresses", new() { ["limit"] = 21 }));
        var orders = await Call("list_my_orders", new());
        Assert.Contains("toman", orders);
        var orderResult = await Call("get_my_order", new() { ["orderId"] = orderId });
        Assert.Contains("fixture-ordered-product", orderResult);
        Assert.Contains("first-tracking", orderResult);
        Assert.DoesNotContain("foreign-address", orderResult);
        Assert.DoesNotContain("never-return-payment-config", orderResult);
        Assert.Contains("first-tracking", await Call("get_my_order_status", new() { ["orderId"] = orderId }));
        foreach (var foreignId in new[] { otherOrderId, deletedOrderId, int.MaxValue })
        {
            Assert.Contains("not_found", await Call("get_my_order", new() { ["orderId"] = foreignId }));
            Assert.Contains("not_found", await Call("get_my_order_status", new() { ["orderId"] = foreignId }));
        }
        // Even if the SDK ignores unknown properties, injected identity cannot replace authenticated owner.
        using var injected = await Raw(CustomerOAuth.McpPath, fullToken, "tools/call",
            ",\"params\":{\"name\":\"get_my_order\",\"arguments\":{\"orderId\":" + otherOrderId + ",\"customerId\":" + otherId + "}}");
        Assert.DoesNotContain("foreign-tracking", await injected.Content.ReadAsStringAsync());
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            var ownPage = await sender.Send(new ListMyOrders(userId, 0, 20));
            Assert.Equal(orderId, Assert.Single(ownPage.Items).Id);
            var detail = (await sender.Send(new ReadMyOrder(userId, orderId, 0, 20))).Item!;
            Assert.Equal(120m, Assert.Single(detail.Lines.Items).UnitPrice);
            Assert.Equal(255m, detail.Order.FinalPrice);
            Assert.Equal("not_found", (await sender.Send(new ReadMyAddress(userId, otherAddressId))).Error);
            Assert.Equal("forbidden", (await sender.Send(new ReadMyProfile(disabledId))).Error);
            Assert.Equal("forbidden", (await sender.Send(new ReadMyProfile(staffId))).Error);
        }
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

        // Cart discovery is independent of other read scopes. Write requires both grants plus operator flag.
        var cartReadToken = await Token(await Code(otherClient, "customer.cart.read", otherHuman), otherClient);
        var cartWriteOnlyToken = await Token(await Code(otherClient, "customer.cart.write", otherHuman), otherClient);
        var cartFullToken = await Token(await Code(otherClient, "customer.cart.read customer.cart.write", otherHuman), otherClient);
        async Task<string[]> CartTools(string bearer)
        {
            using var clientHttp = app.GetTestClient();
            clientHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri(Resource), Name = "cart-scopes" }, clientHttp));
            var inventory = await client.ListToolsAsync();
            foreach (var t in inventory)
            {
                var schema = t.ProtocolTool.InputSchema.GetRawText();
                Assert.DoesNotContain("customerId", schema, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("userId", schema, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("unitPrice", schema, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("cartId", schema, StringComparison.OrdinalIgnoreCase);
            }
            return inventory.Select(t => t.Name).Order().ToArray();
        }
        var readTools = new[] { "customer_health", "get_my_cart", "preview_cart_total", "validate_cart", "validate_discount_code" };
        Assert.Equal(readTools, await CartTools(cartReadToken));
        Assert.Equal(new[] { "customer_health" }, await CartTools(cartWriteOnlyToken));
        Assert.Equal(readTools, await CartTools(cartFullToken));
        app.Configuration["AgentInterface:CartWritesEnabled"] = "true";
        Assert.Equal(readTools, await CartTools(cartReadToken));
        Assert.Equal(new[] { "customer_health" }, await CartTools(cartWriteOnlyToken));
        Assert.Equal(new[] { "add_cart_item", "customer_health", "get_my_cart", "preview_cart_total", "remove_cart_item", "update_cart_item", "validate_cart", "validate_discount_code" }, await CartTools(cartFullToken));
        app.Configuration["AgentInterface:CartWritesEnabled"] = "false";
        Assert.Equal(readTools, await CartTools(cartFullToken));

        // New checkout consent cannot silently enlarge existing cart grants.
        var checkoutOnly = await Token(await Code(otherClient, "customer.checkout.read", otherHuman), otherClient);
        var checkoutWithoutAddress = await Token(await Code(otherClient, "customer.checkout.read customer.cart.read", otherHuman), otherClient);
        var checkoutFull = await Token(await Code(otherClient, "customer.checkout.read customer.cart.read customer.addresses.read", otherHuman), otherClient);
        Assert.Equal(new[] { "customer_health" }, await CartTools(checkoutOnly));
        Assert.Equal(readTools, await CartTools(checkoutWithoutAddress));
        Assert.Equal(new[] { "customer_health", "get_my_address", "get_my_cart", "list_checkout_payment_methods", "list_my_addresses", "preview_cart_total", "preview_checkout", "validate_cart", "validate_discount_code" }, await CartTools(checkoutFull));
        using var ungrantedQuote = await Raw(CustomerOAuth.McpPath, cartReadToken, "tools/call",
            ",\"params\":{\"name\":\"preview_checkout\",\"arguments\":{}}");
        Assert.DoesNotContain("quoteRevision", await ungrantedQuote.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        // Preparing an order is separately consented and default-off; no MCP confirm tool.
        var approvalToken = await Token(await Code(otherClient, "customer.checkout.read customer.checkout.write customer.cart.read customer.addresses.read", otherHuman), otherClient);
        var approvalReadTools = new[] { "customer_health", "get_my_address", "get_my_cart", "list_checkout_payment_methods", "list_my_addresses", "preview_cart_total", "preview_checkout", "validate_cart", "validate_discount_code" };
        Assert.Equal(approvalReadTools, await CartTools(approvalToken));
        const string approvalSecret = "synthetic-storefront-approval-secret-for-tests-only";
        app.Configuration["CustomerCheckout:ApprovalSecret"] = approvalSecret;
        app.Configuration["AgentInterface:CheckoutApprovalsEnabled"] = "true";
        Assert.Equal(approvalReadTools, await CartTools(checkoutFull));
        Assert.Equal(new[] { "create_checkout_session", "customer_health", "get_checkout_receipt", "get_my_address", "get_my_cart", "list_checkout_payment_methods", "list_my_addresses", "preview_cart_total", "preview_checkout", "validate_cart", "validate_discount_code" }, await CartTools(approvalToken));
        var syntheticOperation = Guid.NewGuid();
        var decisionPath = "/api/customer-oauth/checkout/" + syntheticOperation.ToString("D");
        var revision = new string('a', 64);
        var expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30;
        var signature = CustomerCheckoutApprovalEndpoints.Sign(approvalSecret, otherHuman, syntheticOperation, revision, "approve", expires, Resource);
        async Task<HttpResponseMessage> DecisionRequest(string bearer, string decision, string sig, long expiry)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, decisionPath);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["revision"] = revision, ["decision"] = decision, ["expires"] = expiry.ToString(System.Globalization.CultureInfo.InvariantCulture), ["signature"] = sig
            });
            return await http.SendAsync(req);
        }
        using var agentDecision = await DecisionRequest(approvalToken, "approve", signature, expires);
        Assert.False(agentDecision.IsSuccessStatusCode);
        using var unsignedDecision = await DecisionRequest(otherHuman, "approve", new string('0',64), expires);
        Assert.Equal(HttpStatusCode.Forbidden, unsignedDecision.StatusCode);
        using var changedDecision = await DecisionRequest(otherHuman, "deny", signature, expires);
        Assert.Equal(HttpStatusCode.Forbidden, changedDecision.StatusCode);
        using var otherSession = await DecisionRequest(human, "approve", signature, expires);
        Assert.Equal(HttpStatusCode.Forbidden, otherSession.StatusCode);
        using var disabledCommit = await DecisionRequest(otherHuman, "approve", signature, expires);
        Assert.Equal(HttpStatusCode.Forbidden, disabledCommit.StatusCode);
        // Managed payment starts are default-off, sandbox only, and independently signed.
        var payPath = "/api/customer-oauth/managed-payment/" + syntheticOperation.ToString("D");
        const string paymentSecret = "synthetic-managed-payment-secret-test-only";
        app.Configuration["CustomerCheckout:PaymentSecret"] = paymentSecret;
        app.Configuration["ManagedPayment:MerchantId"] = Guid.NewGuid().ToString("D");
        app.Configuration["ManagedPayment:MethodCode"] = "fixture";
        app.Configuration["ManagedPayment:Profile"] = "sandbox";
        var paymentExpiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30;
        var paymentSignature = ManagedPaymentEndpoints.Sign(paymentSecret, otherHuman, syntheticOperation, revision, "start", paymentExpiry, Resource);
        async Task<HttpResponseMessage> PaymentAction(string bearer, string action, string sig, long expiry, bool injectAmount = false)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, payPath);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            var fields = new Dictionary<string, string>
            {
                ["revision"] = revision, ["action"] = action, ["expires"] = expiry.ToString(System.Globalization.CultureInfo.InvariantCulture), ["signature"] = sig
            };
            if (injectAmount) fields["amount"] = "1";
            req.Content = new FormUrlEncodedContent(fields);
            return await http.SendAsync(req);
        }
        using var disabledPayment = await PaymentAction(otherHuman, "start", paymentSignature, paymentExpiry);
        Assert.Equal(HttpStatusCode.NotFound, disabledPayment.StatusCode);
        app.Configuration["AgentInterface:ManagedPaymentReconciliationEnabled"] = "true";
        using var agentPayment = await PaymentAction(approvalToken, "start", paymentSignature, paymentExpiry);
        Assert.False(agentPayment.IsSuccessStatusCode);
        using var unsignedPayment = await PaymentAction(otherHuman, "start", new string('0',64), paymentExpiry);
        Assert.Equal(HttpStatusCode.Forbidden, unsignedPayment.StatusCode);
        using var switchedAction = await PaymentAction(otherHuman, "verify", paymentSignature, paymentExpiry);
        Assert.Equal(HttpStatusCode.Forbidden, switchedAction.StatusCode);
        using var wrongSessionPayment = await PaymentAction(human, "start", paymentSignature, paymentExpiry);
        Assert.Equal(HttpStatusCode.Forbidden, wrongSessionPayment.StatusCode);
        using var injectedAmount = await PaymentAction(otherHuman, "start", paymentSignature, paymentExpiry, true);
        Assert.Equal(HttpStatusCode.BadRequest, injectedAmount.StatusCode);
        using var pausedPayment = await PaymentAction(otherHuman, "start", paymentSignature, paymentExpiry);
        Assert.Equal(HttpStatusCode.Forbidden, pausedPayment.StatusCode);
        app.Configuration["ManagedPayment:Profile"] = "production";
        using var blockedProductionPayment = await PaymentAction(otherHuman, "start", paymentSignature, paymentExpiry);
        Assert.Equal(HttpStatusCode.NotFound, blockedProductionPayment.StatusCode);
        app.Configuration["AgentInterface:ManagedPaymentReconciliationEnabled"] = "false";
        app.Configuration["AgentInterface:CheckoutApprovalsEnabled"] = "false";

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
        async Task SetOtherActive(bool active)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await db.Users.SingleAsync(u => u.Id == otherId);
            user.SetActive(active, otherId);
            await db.SaveChangesAsync();
        }
        await SetOtherActive(false);
        using var disabled = await Raw(CustomerOAuth.McpPath, secondToken);
        Assert.False(disabled.IsSuccessStatusCode);
        await SetOtherActive(true);
        app.Configuration[$"CustomerOAuth:Clients:{otherClient}"] = "false";
        using var removed = await Raw(CustomerOAuth.McpPath, secondToken);
        Assert.False(removed.IsSuccessStatusCode);
    }

    private sealed class RejectGatewayHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Denied tests must not contact the gateway.");
    }

}
