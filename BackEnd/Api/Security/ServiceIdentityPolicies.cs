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
    public static readonly string[] Scopes = [ReadScope, DraftScope, PublishScope];
    public static bool IsKnownScope(string scope) => scope is ReadScope or DraftScope or PublishScope;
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
            !ServiceIdentityPolicies.IsKnownScope(requirement.Scope) || !context.User.HasScope(requirement.Scope) ||
            !ServiceIdentityHosting.IsAllowedClient(config, id)) return;
        var resource = ServiceIdentityHosting.Resource(config);
        if (!context.User.GetAudiences().SequenceEqual(new[] { resource }, StringComparer.Ordinal)) return;
        var ct = (context.Resource as HttpContext)?.RequestAborted ?? CancellationToken.None;
        var client = await applications.FindByClientIdAsync(id, ct);
        if (client is not null &&
            await applications.HasPermissionAsync(client, Permissions.Prefixes.Resource + resource, ct) &&
            await applications.HasPermissionAsync(client, Permissions.Endpoints.Token, ct) &&
            await applications.HasPermissionAsync(client, Permissions.GrantTypes.ClientCredentials, ct) &&
            await applications.HasPermissionAsync(client, Permissions.Prefixes.Scope + requirement.Scope, ct))
            context.Succeed(requirement);
    }
}
