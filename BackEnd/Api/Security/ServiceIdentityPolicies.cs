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
    public static readonly string[] Scopes = [ReadScope, DraftScope, PublishScope, SeoScope];
    public static bool IsKnownScope(string scope) => scope is ReadScope or DraftScope or PublishScope or SeoScope;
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
            ? new[] { ServiceIdentityPolicies.ReadScope, ServiceIdentityPolicies.SeoScope }
            : new[] { requirement.Scope };
        var allowed = candidates.Where(scope => ServiceIdentityPolicies.IsKnownScope(scope)
            && context.User.HasScope(scope)
            && (scope != ServiceIdentityPolicies.SeoScope ||
                (ServiceIdentityPolicies.SeoAllowed(config, id) &&
                 context.User.GetScopes().SequenceEqual(new[] { ServiceIdentityPolicies.SeoScope })))).ToArray();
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
