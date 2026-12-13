using Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using System.ComponentModel;

namespace Api.AgentInterface;

public sealed record ServiceIdentityHealth(string Status, string? ClientId, string? Resource, bool ArticlePublishingEnabled);
public static class ServiceIdentityTool
{
    [McpServerTool(Name = "service_identity_health", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Identity-only staging probe. Not the Studio article profile; no publication is enabled.")]
    public static async Task<ServiceIdentityHealth> Health(IHttpContextAccessor accessor, IAuthorizationService authorization, IConfiguration configuration)
    {
        var http = accessor.HttpContext;
        if (http is null) return new("forbidden", null, null, false);
        var authenticated = await http.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!authenticated.Succeeded || authenticated.Principal is null ||
            !(await authorization.AuthorizeAsync(authenticated.Principal, http, ServiceIdentityPolicies.ReadPolicy)).Succeeded)
            return new("forbidden", null, null, false);
        return new("ok", authenticated.Principal.GetClaim(OpenIddictConstants.Claims.Subject),
            ServiceIdentityHosting.Resource(configuration), false);
    }
}
