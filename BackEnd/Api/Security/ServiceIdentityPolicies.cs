using Microsoft.AspNetCore.Authorization;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using System.Security.Claims;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Api.Security;
public static class ServiceIdentityPolicies
{
    public const string ReadScope = "articles.read";
    public const string DraftScope = "articles.draft.write";
    public const string PublishScope = "articles.publish";
    public const string ReadPolicy = "WorkloadMcpRead";
    public const string DraftPolicy = "WorkloadMcpDraft";
    public const string PublishPolicy = "WorkloadMcpPublish";
    public const string SeoScope = "admin.seo.read";
    public const string SeoPolicy = "WorkloadSeoRead";
    public const string EntryPolicy = "WorkloadMcpEntry";
    internal const string EntryScope = "__workload_entry";
    public const string CatalogScope = "admin.catalog.read";
    public const string InventoryScope = "admin.inventory.read";
    public const string PricingScope = "admin.pricing.read";
    public const string DiscountsScope = "admin.discounts.read";
    public const string OrdersScope = "admin.orders.read";
    public static readonly string[] AdminScopes = [CatalogScope, InventoryScope, PricingScope, DiscountsScope, OrdersScope];
    public static readonly string[] Scopes = [ReadScope, DraftScope, PublishScope, SeoScope, ..AdminScopes];
    public static bool IsKnownScope(string scope) => Scopes.Contains(scope, StringComparer.Ordinal);
    public static bool IsIndependentScope(string scope) => scope == SeoScope || AdminScopes.Contains(scope, StringComparer.Ordinal);
    public static string AdminPolicy(string scope) => "Workload:" + scope;
    public static bool IndependentAllowed(IConfiguration config, string id, string scope) =>
        scope == SeoScope ? SeoAllowed(config, id) :
        AdminScopes.Contains(scope, StringComparer.Ordinal) &&
        config.GetValue<bool>("AdminMcp:Enabled") &&
        config.GetValue<bool>("AdminMcp:Clients:" + id + ":" + scope);
    public static bool SeoAllowed(IConfiguration config, string id) =>
        config.GetValue<bool>("SeoMcp:Enabled") && config.GetValue<bool>("SeoMcp:Clients:" + id);
    public static void AddPolicy(AuthorizationOptions options, string name, string scope) =>
        options.AddPolicy(name, policy =>
        {
            policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
            policy.RequireAuthenticatedUser();
            policy.AddRequirements(new ServiceScopeRequirement(scope));
        });
}
public sealed record ServiceScopeRequirement(string Scope) : IAuthorizationRequirement;
public sealed class ServiceScopeHandler(IOpenIddictApplicationManager applications, IConfiguration config)
    : AuthorizationHandler<ServiceScopeRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ServiceScopeRequirement requirement)
    {
        var id = context.User.GetClaim(Claims.Subject);
        if (context.User.Identity?.IsAuthenticated != true || id is null || !ServiceClientProvisioning.ValidId(id) ||
            !ServiceIdentityHosting.IsAllowedClient(config, id)) return;
        // Entry is OR, not a bypass: each candidate must satisfy the same live scope/grant checks.
        var candidates = requirement.Scope == ServiceIdentityPolicies.EntryScope
            ? new[] { ServiceIdentityPolicies.ReadScope, ServiceIdentityPolicies.SeoScope }.Concat(ServiceIdentityPolicies.AdminScopes).ToArray()
            : new[] { requirement.Scope };
        var allowed = candidates.Where(scope => ServiceIdentityPolicies.IsKnownScope(scope)
            && context.User.HasScope(scope)
            && (!ServiceIdentityPolicies.IsIndependentScope(scope) ||
                (ServiceIdentityPolicies.IndependentAllowed(config, id, scope) &&
                 context.User.GetScopes().SequenceEqual(new[] { scope }, StringComparer.Ordinal)))).ToArray();
        if (allowed.Length == 0) return;
        var resource = ServiceIdentityHosting.Resource(config);
        if (!context.User.GetAudiences().SequenceEqual(new[] { resource }, StringComparer.Ordinal)) return;
        var ct = (context.Resource as HttpContext)?.RequestAborted ?? CancellationToken.None;
        var client = await applications.FindByClientIdAsync(id, ct);
        if (client is not null &&
            await applications.HasPermissionAsync(client, Permissions.Prefixes.Resource + resource, ct) &&
            await applications.HasPermissionAsync(client, Permissions.Endpoints.Token, ct) &&
            await applications.HasPermissionAsync(client, Permissions.GrantTypes.ClientCredentials, ct))
            foreach (var scope in allowed)
                if (await applications.HasPermissionAsync(client, Permissions.Prefixes.Scope + scope, ct))
                {
                    context.Succeed(requirement);
                    return;
                }
    }
}
