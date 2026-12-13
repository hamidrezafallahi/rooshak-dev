using Api.Security;
using Microsoft.AspNetCore.Authentication;
using ModelContextProtocol.Server;
using OpenIddict.Validation.AspNetCore;
using System.ComponentModel;

namespace Api.AgentInterface;

public sealed record CustomerIdentityHealth(string Status, string? ClientId, string[] Scopes, bool BusinessToolsEnabled);
public static class CustomerIdentityTool
{
    [McpServerTool(Name = "customer_health", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Check delegated identity and granted scopes. Read tools require their own granted scopes; no business mutations.")]
    public static async Task<CustomerIdentityHealth> Health(IHttpContextAccessor accessor)
    {
        var http = accessor.HttpContext;
        if (http is null) return new("forbidden", null, [], false);
        var authenticated = await http.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        var delegation = authenticated.Succeeded && authenticated.Principal != null
            ? await CustomerOAuth.Resolve(http, authenticated.Principal) : null;
        return delegation is null ? new("forbidden", null, [], false) : new("ok", delegation.ClientId, delegation.Scopes, delegation.Scopes.Any(s => s is "customer.profile.read" or "customer.addresses.read" or "customer.orders.read" or "customer.cart.read"));
    }
}
