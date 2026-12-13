using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using OnlineShop.Domain.Interfaces;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Api.Security;

// Pilot: explicit pre-registered clients, authorization code + S256 only.
// The same issuer/store is reused, but the audience, subject namespace, permissions
// and authentication policies are disjoint from machine and ordinary website JWTs.
public static class CustomerOAuth
{
    public const string McpPath = "/mcp/customer";
    public const string MetadataPath = "/.well-known/oauth-protected-resource/mcp/customer";
    public const string AuthorizePath = "/api/service-identity/authorize";
    public const string McpPolicy = "DelegatedCustomerMcp";
    public const string HumanPolicy = "CustomerConsentHuman";
    public const string SubjectPrefix = "customer:";
    public const string ClientPrefix = "customer-client-";
    public const string ClientClaim = "rooshak_customer_client";
    public static readonly string[] Scopes = ["customer.profile.read", "customer.addresses.read", "customer.orders.read", "customer.cart.read", "customer.cart.write", "customer.checkout.read", "customer.checkout.write"];
    public static bool ReservedClientId(string? id) => id?.StartsWith(ClientPrefix, StringComparison.Ordinal) == true;
    public static bool IsKnownScope(string scope) => Scopes.Contains(scope, StringComparer.Ordinal);
    public static bool Enabled(IConfiguration config) => config.GetValue<bool>("AgentInterface:CustomerEnabled") && config.GetValue<bool>("ServiceIdentity:Enabled");
    public static string Resource(IConfiguration config)
    {
        if (!Uri.TryCreate(config["ServiceIdentity:Issuer"], UriKind.Absolute, out var issuer) ||
            issuer.Scheme != "https" || issuer.AbsolutePath != "/api/service-identity/" ||
            issuer.UserInfo.Length != 0 || issuer.Query.Length != 0 || issuer.Fragment.Length != 0)
            throw new InvalidOperationException("Customer MCP requires an exact HTTPS issuer.");
        return issuer.GetLeftPart(UriPartial.Authority) + McpPath;
    }
    public static Uri ConsentOrigin(IConfiguration config)
    {
        if (!Uri.TryCreate(config["CustomerOAuth:ConsentOrigin"], UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new InvalidOperationException("Configure the trusted HTTPS storefront consent origin.");
        return origin;
    }

    public static OpenIddictApplicationDescriptor CreateDescriptor(string id, string redirectUri, IEnumerable<string> scopes, string resource)
    {
        if (!ReservedClientId(id) || !Regex.IsMatch(id, "^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Invalid dedicated customer client ID.");
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var redirect) || redirect.Scheme != "https" ||
            redirect.UserInfo.Length != 0 || redirect.Fragment.Length != 0 || redirect.Query.Length != 0 ||
            redirect.AbsoluteUri != redirectUri || redirectUri.Length > 500)
            throw new InvalidOperationException("Register an exact HTTPS callback without query or fragment.");
        if (!Uri.TryCreate(resource, UriKind.Absolute, out var target) || target.Scheme != "https" ||
            target.AbsolutePath != McpPath || target.UserInfo.Length != 0 || target.Query.Length != 0 || target.Fragment.Length != 0)
            throw new InvalidOperationException("Invalid customer resource.");
        var requested = scopes.Distinct(StringComparer.Ordinal).ToArray();
        if (requested.Length == 0 || requested.Any(s => !IsKnownScope(s))) throw new InvalidOperationException("Invalid customer scopes.");
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = id, DisplayName = id, ClientType = ClientTypes.Public
        };
        descriptor.RedirectUris.Add(redirect);
        descriptor.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token,
            Permissions.GrantTypes.AuthorizationCode, Permissions.ResponseTypes.Code,
            Permissions.Prefixes.Resource + resource]);
        descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
        foreach (var scope in requested) descriptor.Permissions.Add(Permissions.Prefixes.Scope + scope);
        return descriptor;
    }

    public static async Task<bool> TryRunProvisioningAsync(WebApplication app)
    {
        var op = app.Configuration["rooshak-customer-client"];
        if (string.IsNullOrEmpty(op)) return false;
        if (!Enabled(app.Configuration)) throw new InvalidOperationException("Customer OAuth pilot is disabled.");
        if (op is not ("create" or "revoke")) throw new InvalidOperationException("Use create or revoke.");
        var id = app.Configuration["CustomerOAuth:Provision:ClientId"] ?? "";
        if (!ReservedClientId(id) || !Regex.IsMatch(id, "^[a-z0-9][a-z0-9._-]{2,63}$"))
            throw new InvalidOperationException("Invalid dedicated customer client ID.");
        await using var scope = app.Services.CreateAsyncScope();
        var apps = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var grants = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var existing = await apps.FindByClientIdAsync(id);
        if (op == "create")
        {
            if (existing != null || !app.Configuration.GetValue<bool>($"CustomerOAuth:Clients:{id}"))
                throw new InvalidOperationException("New client ID and explicit operator allowlist are required.");
            await apps.CreateAsync(CreateDescriptor(id, app.Configuration["CustomerOAuth:Provision:RedirectUri"] ?? "",
                app.Configuration.GetSection("CustomerOAuth:Provision:Scopes").Get<string[]>() ?? [], Resource(app.Configuration)));
        }
        else
        {
            if (existing == null || !await apps.HasClientTypeAsync(existing, ClientTypes.Public)) throw new InvalidOperationException("Dedicated public client not found.");
            var descriptor = new OpenIddictApplicationDescriptor();
            await apps.PopulateAsync(descriptor, existing);
            descriptor.Permissions.Clear();
            await apps.UpdateAsync(existing, descriptor);
            var appId = (await apps.GetIdAsync(existing))!;
            await grants.RevokeByApplicationIdAsync(appId);
            await tokens.RevokeByApplicationIdAsync(appId);
        }
        return true;
    }

    public static void AddAuthorization(IServiceCollection services)
    {
        services.AddScoped<IAuthorizationHandler, CustomerMcpAuthorizationHandler>();
        services.AddAuthorization(options =>
        {
            options.AddPolicy(HumanPolicy, policy => policy.AddAuthenticationSchemes("Bearer").RequireAuthenticatedUser());
            options.AddPolicy(McpPolicy, policy => policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser().AddRequirements(new CustomerMcpRequirement()));
        });
    }

    public static void MapEndpoints(WebApplication app)
    {
        // Force the result-writing minimal API overload. A RequestDelegate would
        // discard Task<IResult> from this HttpContext-only method (ASP0016).
        app.MapGet(AuthorizePath, (Func<HttpContext, Task<IResult>>)BeginConsent).AllowAnonymous();
        app.MapPost(AuthorizePath, ApproveConsent).RequireAuthorization(HumanPolicy);
        app.MapGet("/api/customer-oauth/session", Session).RequireAuthorization(HumanPolicy);
        app.MapGet("/api/customer-oauth/grants", ListGrants).RequireAuthorization(HumanPolicy);
        app.MapPost("/api/customer-oauth/grants/{id}/revoke", RevokeGrant).RequireAuthorization(HumanPolicy);
        app.MapPost("/api/customer-oauth/grants/revoke-all", RevokeAll).RequireAuthorization(HumanPolicy);
        CustomerCheckoutApprovalEndpoints.Map(app);
        ManagedPaymentEndpoints.Map(app);
    }

    private static IResult Error(string error) => Results.Forbid(new AuthenticationProperties(new Dictionary<string, string?>
    {
        [OpenIddictServerAspNetCoreConstants.Properties.Error] = error
    }), [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);

    private static bool CorrectOrigin(HttpContext ctx, IConfiguration config)
    {
        var resource = new Uri(Resource(config));
        return ctx.Request.IsHttps && string.Equals(ctx.Request.Host.Host, resource.Host, StringComparison.OrdinalIgnoreCase) &&
            (ctx.Request.Host.Port ?? 443) == resource.Port;
    }

    private static async Task<object?> CurrentClient(HttpContext ctx, string? id, IEnumerable<string> scopes, IServiceProvider? services = null)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!Enabled(config) || !ReservedClientId(id) || !config.GetValue<bool>($"CustomerOAuth:Clients:{id}")) return null;
        var requested = scopes.ToArray();
        if (requested.Length == 0 || requested.Any(s => !IsKnownScope(s))) return null;
        var apps = (services ?? ctx.RequestServices).GetRequiredService<IOpenIddictApplicationManager>();
        var ct = ctx.RequestAborted;
        var client = await apps.FindByClientIdAsync(id!, ct);
        if (client == null || !await apps.HasClientTypeAsync(client, ClientTypes.Public, ct) ||
            await apps.HasPermissionAsync(client, Permissions.GrantTypes.ClientCredentials, ct)) return null;
        foreach (var permission in new[] { Permissions.Endpoints.Authorization, Permissions.Endpoints.Token,
            Permissions.GrantTypes.AuthorizationCode, Permissions.ResponseTypes.Code, Permissions.Prefixes.Resource + Resource(config) }
            .Concat(requested.Select(s => Permissions.Prefixes.Scope + s)))
            if (!await apps.HasPermissionAsync(client, permission, ct)) return null;
        return client;
    }

    private static bool ExactResource(Microsoft.Extensions.Primitives.StringValues values, IConfiguration config) =>
        values.Count == 1 && string.Equals(values[0], Resource(config), StringComparison.Ordinal);

    private static bool ValidAuthorizationRequest(OpenIddictRequest request, IConfiguration config) =>
        request.ResponseType == "code" && (request.ResponseMode == null || request.ResponseMode == "query") &&
        request.CodeChallengeMethod == "S256" && request.CodeChallenge is { Length: 43 } &&
        request.State is { Length: >= 16 and <= 512 } && request.RedirectUri is { Length: > 0 and <= 500 } &&
        request.GetResources().SequenceEqual(new[] { Resource(config) }, StringComparer.Ordinal) &&
        request.GetScopes().Length > 0 && request.GetScopes().All(IsKnownScope) &&
        string.IsNullOrEmpty(request.RequestUri) && string.IsNullOrEmpty((string?)request.GetParameter("request")) &&
        (string.IsNullOrEmpty(request.Prompt) || request.Prompt == "consent");

    private static async Task<IResult> BeginConsent(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var request = ctx.GetOpenIddictServerRequest();
        if (!CorrectOrigin(ctx, config) || request == null || !ExactResource(ctx.Request.Query["resource"], config) ||
            !ValidAuthorizationRequest(request, config) || await CurrentClient(ctx, request.ClientId, request.GetScopes()) == null)
            return Results.BadRequest(new { error = "invalid_request" });
        var query = QueryString.Create(new Dictionary<string, string?>
        {
            ["client_id"] = request.ClientId, ["redirect_uri"] = request.RedirectUri, ["response_type"] = "code",
            ["scope"] = string.Join(" ", request.GetScopes()), ["state"] = request.State,
            ["code_challenge"] = request.CodeChallenge, ["code_challenge_method"] = "S256",
            ["resource"] = Resource(config), ["response_mode"] = "query"
        });
        return Results.Redirect(new Uri(ConsentOrigin(config), "/auth/agent-consent").AbsoluteUri + query);
    }

    private static async Task<IResult> ApproveConsent(HttpContext ctx, IUserRepository users,
        IOpenIddictApplicationManager apps, IOpenIddictAuthorizationManager grants)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var request = ctx.GetOpenIddictServerRequest();
        if (!CorrectOrigin(ctx, config) || request == null || !ValidAuthorizationRequest(request, config))
            return Error(global::OpenIddict.Abstractions.OpenIddictConstants.Errors.InvalidRequest);
        var client = await CurrentClient(ctx, request.ClientId, request.GetScopes());
        var actor = await ActiveActorAsync(ctx, users);
        if (actor == null || actor.RoleId != 6 || client == null) return Error(global::OpenIddict.Abstractions.OpenIddictConstants.Errors.AccessDenied);
        if (!ctx.Request.HasFormContentType) return Error(global::OpenIddict.Abstractions.OpenIddictConstants.Errors.InvalidRequest);
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        if (!ExactResource(form["resource"], config)) return Error("invalid_target");
        if (form["decision"].Count != 1 || form["decision"][0] != "approve") return Error(global::OpenIddict.Abstractions.OpenIddictConstants.Errors.AccessDenied);
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType);
        var subject = SubjectPrefix + actor.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        identity.SetClaim(Claims.Subject, subject);
        identity.AddClaim(new Claim(ClientClaim, request.ClientId!).SetDestinations(Destinations.AccessToken));
        identity.SetScopes(request.GetScopes());
        identity.SetResources(Resource(config));
        var descriptor = new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = await apps.GetIdAsync(client, ctx.RequestAborted),
            Subject = subject, Status = Statuses.Valid, Type = AuthorizationTypes.Permanent
        };
        descriptor.Scopes.UnionWith(request.GetScopes());
        var grant = await grants.CreateAsync(descriptor, ctx.RequestAborted);
        identity.SetAuthorizationId(await grants.GetIdAsync(grant, ctx.RequestAborted));
        return Results.SignIn(new ClaimsPrincipal(identity), authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    public static async Task<IResult> ExchangeCode(HttpContext ctx, OpenIddictRequest request)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!Enabled(config) || !CorrectOrigin(ctx, config) || !ctx.Request.HasFormContentType ||
            !ExactResource((await ctx.Request.ReadFormAsync(ctx.RequestAborted))["resource"], config) ||
            !request.GetResources().SequenceEqual(new[] { Resource(config) }, StringComparer.Ordinal))
            return Error("invalid_target");
        var auth = await ctx.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var principal = auth.Principal;
        if (principal == null || principal.GetClaim(ClientClaim) != request.ClientId ||
            !principal.GetResources().SequenceEqual(new[] { Resource(config) }, StringComparer.Ordinal) ||
            (!request.GetScopes().IsEmpty && !request.GetScopes().ToHashSet(StringComparer.Ordinal).SetEquals(principal.GetScopes())) ||
            await Resolve(ctx, principal, checkAudience: false) == null)
            return Error(global::OpenIddict.Abstractions.OpenIddictConstants.Errors.InvalidGrant);
        // No refresh token, user roles, login JWT or implicit scope enlargement.
        return Results.SignIn(principal, authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    public sealed record Delegation(int CustomerId, string ClientId, string GrantId, string[] Scopes);
    public static async Task<Delegation?> Resolve(HttpContext ctx, ClaimsPrincipal principal, bool checkAudience = true)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!Enabled(config) || principal.Identity?.IsAuthenticated != true ||
            (checkAudience && !principal.GetAudiences().SequenceEqual(new[] { Resource(config) }, StringComparer.Ordinal))) return null;
        var subject = principal.GetClaim(Claims.Subject);
        if (subject == null || !subject.StartsWith(SubjectPrefix, StringComparison.Ordinal) ||
            !int.TryParse(subject[SubjectPrefix.Length..], out var userId) || userId <= 0 ||
            subject != SubjectPrefix + userId.ToString(System.Globalization.CultureInfo.InvariantCulture)) return null;
        var clientId = principal.GetClaim(ClientClaim);
        var scopes = principal.GetScopes();
        var client = await CurrentClient(ctx, clientId, scopes);
        var grantId = principal.GetAuthorizationId();
        if (client == null || string.IsNullOrWhiteSpace(grantId)) return null;
        var apps = ctx.RequestServices.GetRequiredService<IOpenIddictApplicationManager>();
        var grants = ctx.RequestServices.GetRequiredService<IOpenIddictAuthorizationManager>();
        var grant = await grants.FindByIdAsync(grantId, ctx.RequestAborted);
        if (grant == null || !await grants.HasStatusAsync(grant, Statuses.Valid, ctx.RequestAborted) ||
            await grants.GetSubjectAsync(grant, ctx.RequestAborted) != subject ||
            await grants.GetApplicationIdAsync(grant, ctx.RequestAborted) != await apps.GetIdAsync(client, ctx.RequestAborted) ||
            !(await grants.GetScopesAsync(grant, ctx.RequestAborted)).ToHashSet(StringComparer.Ordinal).SetEquals(scopes)) return null;
        var actor = await ctx.RequestServices.GetRequiredService<IUserRepository>().GetByIdAsync(userId);
        return actor is { IsActive: true, IsDeleted: false, RoleId: 6 } ? new(userId, clientId!, grantId, scopes.ToArray()) : null;
    }

    internal static async Task<bool> IsLiveCheckoutGrant(HttpContext ctx, global::Application.Capabilities.Customer.CheckoutBinding binding)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!Enabled(config) || !CorrectOrigin(ctx, config) || binding.Resource != Resource(config)) return false;
        // A new identity context avoids reusing tracked grant/client state across the two checks.
        await using var scope = ctx.RequestServices.CreateAsyncScope();
        var grants = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var apps = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var ct = ctx.RequestAborted;
        var grant = await grants.FindByIdAsync(binding.GrantId, ct);
        if (grant == null || !await grants.HasStatusAsync(grant, Statuses.Valid, ct) ||
            await grants.GetSubjectAsync(grant, ct) != SubjectPrefix + binding.CustomerId.ToString(System.Globalization.CultureInfo.InvariantCulture)) return false;
        var scopes = await grants.GetScopesAsync(grant, ct);
        if (!CustomerCheckoutApprovalEndpoints.RequiredScopes.All(s => scopes.Contains(s, StringComparer.Ordinal))) return false;
        var client = await CurrentClient(ctx, binding.ClientId, scopes, scope.ServiceProvider);
        if (client == null || await grants.GetApplicationIdAsync(grant, ct) != await apps.GetIdAsync(client, ct)) return false;
        var actor = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByIdAsync(binding.CustomerId);
        return actor is { IsActive: true, IsDeleted: false, RoleId: 6 };
    }

    private static async Task<OnlineShop.Domain.Entities.User?> ActiveActorAsync(HttpContext ctx, IUserRepository users)
    {
        if (ctx.User.Identity?.IsAuthenticated != true ||
            !int.TryParse(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) || id <= 0) return null;
        var actor = await users.GetByIdAsync(id);
        return actor is { IsActive: true, IsDeleted: false, RoleId: 6 } ? actor : null;
    }

    private static async Task<IResult> Session(HttpContext ctx, IUserRepository users)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!CorrectOrigin(ctx, ctx.RequestServices.GetRequiredService<IConfiguration>())) return Results.NotFound();
        var actor = await ActiveActorAsync(ctx, users);
        return actor is { RoleId: 6 } ? Results.Ok(new { displayName = actor.FullName }) : Results.Forbid();
    }

    private static async Task<IResult> ListGrants(HttpContext ctx, IUserRepository users, IOpenIddictAuthorizationManager grants,
        IOpenIddictApplicationManager apps)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var actor = await ActiveActorAsync(ctx, users);
        if (!CorrectOrigin(ctx, ctx.RequestServices.GetRequiredService<IConfiguration>())) return Results.NotFound();
        if (actor == null) return Results.Unauthorized();
        var items = new List<object>();
        var examined = 0;
        await foreach (var grant in grants.FindBySubjectAsync(SubjectPrefix + actor.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ctx.RequestAborted))
        {
            if (++examined > 1000) break;
            if (!await grants.HasStatusAsync(grant, Statuses.Valid, ctx.RequestAborted)) continue;
            var appId = await grants.GetApplicationIdAsync(grant, ctx.RequestAborted);
            var app = appId == null ? null : await apps.FindByIdAsync(appId, ctx.RequestAborted);
            if (app == null) continue;
            items.Add(new { id = await grants.GetIdAsync(grant, ctx.RequestAborted), clientId = await apps.GetClientIdAsync(app, ctx.RequestAborted), scopes = await grants.GetScopesAsync(grant, ctx.RequestAborted) });
            if (items.Count >= 100) break;
        }
        return Results.Ok(new { items });
    }

    private static async Task<IResult> RevokeAll(HttpContext ctx, IUserRepository users,
        IOpenIddictAuthorizationManager grants, IOpenIddictTokenManager tokens)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!CorrectOrigin(ctx, ctx.RequestServices.GetRequiredService<IConfiguration>())) return Results.NotFound();
        var actor = await ActiveActorAsync(ctx, users);
        if (actor == null) return Results.Unauthorized();
        var subject = SubjectPrefix + actor.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await grants.RevokeBySubjectAsync(subject, ctx.RequestAborted);
        await tokens.RevokeBySubjectAsync(subject, ctx.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeGrant(string id, HttpContext ctx, IUserRepository users,
        IOpenIddictAuthorizationManager grants, IOpenIddictTokenManager tokens)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        var actor = await ActiveActorAsync(ctx, users);
        if (!CorrectOrigin(ctx, ctx.RequestServices.GetRequiredService<IConfiguration>())) return Results.NotFound();
        if (actor == null) return Results.Unauthorized();
        if (!Regex.IsMatch(id, "^[A-Za-z0-9-]{1,100}$")) return Results.NotFound();
        var grant = await grants.FindByIdAsync(id, ctx.RequestAborted);
        if (grant == null || await grants.GetSubjectAsync(grant, ctx.RequestAborted) != SubjectPrefix + actor.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            return Results.NotFound();
        if (await grants.HasStatusAsync(grant, Statuses.Valid, ctx.RequestAborted) &&
            !await grants.TryRevokeAsync(grant, ctx.RequestAborted))
            return Results.Conflict();
        await tokens.RevokeByAuthorizationIdAsync(id, ctx.RequestAborted);
        return Results.NoContent();
    }
}

public sealed record CustomerMcpRequirement : IAuthorizationRequirement;
public sealed class CustomerMcpAuthorizationHandler : AuthorizationHandler<CustomerMcpRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, CustomerMcpRequirement requirement)
    {
        if (context.Resource is HttpContext http && await CustomerOAuth.Resolve(http, context.User) != null)
            context.Succeed(requirement);
    }
}
