using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OnlineShop.Infrastructure.Persistence;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Api.Security;

public static class ServiceIdentityHosting
{
    public const string TokenPath = "/api/service-identity/token";
    public const string McpPath = "/mcp/service";
    public const string MetadataPath = "/.well-known/oauth-protected-resource/mcp/service";

    public static Uri Issuer(IConfiguration configuration)
    {
        if (!Uri.TryCreate(configuration["ServiceIdentity:Issuer"], UriKind.Absolute, out var issuer) ||
            issuer.Scheme != Uri.UriSchemeHttps || issuer.AbsolutePath != "/api/service-identity/" ||
            issuer.UserInfo.Length != 0 || issuer.Query.Length != 0 || issuer.Fragment.Length != 0 ||
            issuer.AbsoluteUri != configuration["ServiceIdentity:Issuer"])
            throw new InvalidOperationException("Configure a canonical HTTPS issuer ending in /api/service-identity/.");
        return issuer;
    }
    public static string Resource(IConfiguration configuration) => Issuer(configuration).GetLeftPart(UriPartial.Authority) + McpPath;
    public static bool IsAllowedClient(IConfiguration configuration, string id) =>
        configuration.GetValue<bool>("AgentInterface:ServiceEnabled") &&
        configuration.GetValue<bool>("ServiceIdentity:WorkloadMcpClients:" + id);

    public static bool AddServiceIdentity(this IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment)
    {
        if (!configuration.GetValue<bool>("ServiceIdentity:Enabled"))
        {
            if (configuration.GetValue<bool>("AgentInterface:ServiceEnabled") || configuration.GetValue<bool>("AgentInterface:CustomerEnabled"))
                throw new InvalidOperationException("Workload MCP requires service identity.");
            return false;
        }
        // The same operator gate applies to the OAuth host, including provisioning.
        if (!environment.IsDevelopment() && !environment.IsStaging() &&
            !(environment.IsProduction() && configuration.GetValue<bool>("AgentInterface:ProductionEnabled")))
            throw new InvalidOperationException("Service identity requires Development/Staging or explicit Production activation.");
        var connection = configuration.GetConnectionString("ServiceIdentity");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("A dedicated ServiceIdentity connection string is required.");
        var identityDb = new NpgsqlConnectionStringBuilder(connection);
        var shopConnection = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(identityDb.Database) ||
            (!string.IsNullOrWhiteSpace(shopConnection) &&
             string.Equals(identityDb.Database, new NpgsqlConnectionStringBuilder(shopConnection).Database, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Service identity must use a separate database.");
        var issuer = Issuer(configuration);
        var resource = Resource(configuration);
        var customerEnabled = CustomerOAuth.Enabled(configuration);
        if (customerEnabled) _ = CustomerOAuth.ConsentOrigin(configuration);
        X509Certificate2? signing = null, encryption = null;
        if (!environment.IsDevelopment())
        {
            signing = LoadCertificate(configuration, "Signing");
            encryption = LoadCertificate(configuration, "Encryption");
            if (signing.Thumbprint == encryption.Thumbprint)
                throw new InvalidOperationException("Signing and encryption certificates must differ.");
        }
        services.AddDbContext<ServiceIdentityDbContext>(options => ServiceIdentityDbContext.Configure(options, connection));
        services.AddOpenIddict().AddCore(options =>
        {
            options.UseEntityFrameworkCore().UseDbContext<ServiceIdentityDbContext>();
            options.DisableEntityCaching();
        }).AddServer(options =>
        {
            options.SetIssuer(issuer);
            options.SetTokenEndpointUris(new Uri(issuer, "token"));
            options.SetConfigurationEndpointUris(new Uri(issuer, ".well-known/openid-configuration"),
                new Uri(issuer.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-authorization-server/api/service-identity/"));
            options.SetJsonWebKeySetEndpointUris(new Uri(issuer, "jwks"));
            options.AllowClientCredentialsFlow();
            if (customerEnabled)
            {
                options.SetAuthorizationEndpointUris(new Uri(issuer, "authorize"));
                options.AllowAuthorizationCodeFlow();
                options.RequireProofKeyForCodeExchange();
                options.SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(2));
                options.RegisterResources(CustomerOAuth.Resource(configuration));
                options.RegisterScopes(CustomerOAuth.Scopes);
                options.UseAspNetCore().EnableAuthorizationEndpointPassthrough();
            }
            options.RegisterResources(resource);
            options.RegisterScopes(ServiceIdentityPolicies.Scopes);
            options.SetAccessTokenLifetime(TimeSpan.FromMinutes(5));
            if (environment.IsDevelopment()) options.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
            else options.AddSigningCertificate(signing!).AddEncryptionCertificate(encryption!);
            options.UseAspNetCore().EnableTokenEndpointPassthrough();
        }).AddValidation(options =>
        {
            options.UseLocalServer();
            options.AddAudiences(resource);
            if (customerEnabled) options.AddAudiences(CustomerOAuth.Resource(configuration));
            options.EnableTokenEntryValidation();
            options.UseAspNetCore();
        });
        services.AddScoped<IAuthorizationHandler, ServiceScopeHandler>();
        if (customerEnabled) CustomerOAuth.AddAuthorization(services);
        services.AddAuthorization(options =>
        {
            ServiceIdentityPolicies.AddPolicy(options, ServiceIdentityPolicies.ReadPolicy, ServiceIdentityPolicies.ReadScope);
            ServiceIdentityPolicies.AddPolicy(options, ServiceIdentityPolicies.DraftPolicy, ServiceIdentityPolicies.DraftScope);
            ServiceIdentityPolicies.AddPolicy(options, ServiceIdentityPolicies.PublishPolicy, ServiceIdentityPolicies.PublishScope);
            ServiceIdentityPolicies.AddPolicy(options, ServiceIdentityPolicies.SeoPolicy, ServiceIdentityPolicies.SeoScope);
            ServiceIdentityPolicies.AddPolicy(options, ServiceIdentityPolicies.EntryPolicy, ServiceIdentityPolicies.EntryScope);
            foreach (var scope in ServiceIdentityPolicies.AdminScopes)
                ServiceIdentityPolicies.AddPolicy(options, ServiceIdentityPolicies.AdminPolicy(scope), scope);
        });
        return true;
    }

    private static X509Certificate2 LoadCertificate(IConfiguration configuration, string name)
    {
        var path = configuration[$"ServiceIdentity:{name}CertificatePath"];
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException($"{name} certificate path is required.");
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, configuration[$"ServiceIdentity:{name}CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet);
        using var key = certificate.GetRSAPrivateKey();
        var now = DateTime.UtcNow;
        if (key is null || key.KeySize < 2048 || certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now)
        {
            certificate.Dispose();
            throw new InvalidOperationException($"{name} certificate must have a current RSA private key of at least 2048 bits.");
        }
        return certificate;
    }

    // Force the minimal API route-handler overload. RequestDelegate accepts Task<IResult>
    // as Task and silently discards SignIn/Forbid (ASP0016).
    public static void MapServiceIdentityEndpoints(this WebApplication app)
    {
        app.MapPost(TokenPath, (Delegate)IssueToken).AllowAnonymous();
        if (CustomerOAuth.Enabled(app.Configuration)) CustomerOAuth.MapEndpoints(app);
    }

    private static IResult Deny(string error) => Results.Forbid(new AuthenticationProperties(new Dictionary<string, string?>
    {
        [OpenIddictServerAspNetCoreConstants.Properties.Error] = error
    }), new[] { OpenIddictServerAspNetCoreDefaults.AuthenticationScheme });

    private static async Task<IResult> IssueToken(HttpContext context)
    {
        var request = context.GetOpenIddictServerRequest();
        if (request is null) return Results.NotFound();
        if (request.IsAuthorizationCodeGrantType()) return await CustomerOAuth.ExchangeCode(context, request);
        // OpenIddict can normalize/infer resources for a registered client. Our MCP
        // contract requires the caller to explicitly send exactly one resource in
        // the original form, not merely obtain the correct effective audience.
        // OpenIddict has already authenticated the client before passthrough.
        if (!context.Request.HasFormContentType) return Deny("invalid_target");
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        var resource = Resource(config);
        if (!form.TryGetValue("resource", out var rawResources) || rawResources.Count != 1 ||
            !string.Equals(rawResources[0], resource, StringComparison.Ordinal))
            return Deny("invalid_target");
        var scopes = request.GetScopes();
        if (!form.TryGetValue("scope", out var rawScopes) || rawScopes.Count != 1 ||
            string.IsNullOrWhiteSpace(rawScopes[0]) ||
            !request.IsClientCredentialsGrantType() || string.IsNullOrWhiteSpace(request.ClientId) ||
            !ServiceClientProvisioning.ValidId(request.ClientId) || scopes.IsEmpty ||
            scopes.Any(s => !ServiceIdentityPolicies.IsKnownScope(s)))
            return Deny(OpenIddictConstants.Errors.InvalidScope);
        // Each administrative report scope is a distinct token/profile, never mixed with Studio or another report.
        if (scopes.Any(ServiceIdentityPolicies.IsIndependentScope) &&
            (scopes.Length != 1 || !ServiceIdentityPolicies.IndependentAllowed(config, request.ClientId, scopes[0])))
            return Deny(OpenIddictConstants.Errors.InvalidScope);
        var manager = context.RequestServices.GetRequiredService<IOpenIddictApplicationManager>();
        var client = await manager.FindByClientIdAsync(request.ClientId, context.RequestAborted);
        if (!IsAllowedClient(config, request.ClientId) || client is null ||
            !request.GetResources().SequenceEqual(new[] { resource }, StringComparer.Ordinal) ||
            !await manager.HasPermissionAsync(client, Permissions.Prefixes.Resource + resource, context.RequestAborted))
            return Deny("invalid_target");
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType);
        identity.SetClaim(Claims.Subject, request.ClientId);
        identity.SetScopes(scopes);
        identity.SetResources(resource);
        return Results.SignIn(new ClaimsPrincipal(identity), authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    public static async Task RunProvisioningAsync(WebApplication app, string operation)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await ServiceClientProvisioning.RunAsync(operation, app.Configuration,
            scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>(),
            scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>(),
            scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("ServiceIdentity"));
    }
}
