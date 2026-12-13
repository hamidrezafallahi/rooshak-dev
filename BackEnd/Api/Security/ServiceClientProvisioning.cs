using System.Text.RegularExpressions;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Api.Security;

/// <summary>Operator CLI, not an HTTP endpoint. Never accept or log secrets in command arguments.</summary>
public static class ServiceClientProvisioning
{
    public static OpenIddictApplicationDescriptor CreateDescriptor(string clientId, string secret,
        IEnumerable<string> scopes, string resource)
    {
        ValidateId(clientId);
        ValidateSecret(secret);
        var permitted = scopes.Distinct(StringComparer.Ordinal).ToArray();
        if (permitted.Length == 0 || permitted.Any(scope => !ServiceIdentityPolicies.IsKnownScope(scope)))
            throw new InvalidOperationException("Provide at least one supported service scope.");
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            ClientSecret = secret,
            ClientType = ClientTypes.Confidential,
            DisplayName = clientId
        };
        descriptor.Permissions.Add(Permissions.Endpoints.Token);
        descriptor.Permissions.Add(Permissions.GrantTypes.ClientCredentials);
        
        {
            if (!Uri.TryCreate(resource, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.AbsolutePath != ServiceIdentityHosting.McpPath || uri.Query.Length != 0 ||
                uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 || uri.AbsoluteUri != resource)
                throw new InvalidOperationException("Invalid workload MCP resource.");
            descriptor.Permissions.Add(Permissions.Prefixes.Resource + resource);
        }
        foreach (var scope in permitted)
            descriptor.Permissions.Add(Permissions.Prefixes.Scope + scope);
        return descriptor;
    }

    public static async Task RunAsync(string operation, IConfiguration configuration,
        IOpenIddictApplicationManager applications, IOpenIddictTokenManager tokens, ILogger logger)
    {
        if (operation is not ("create" or "rotate" or "revoke"))
            throw new InvalidOperationException("Use create, rotate or revoke.");
        var clientId = configuration["ServiceIdentity:Provision:ClientId"] ?? "";
        ValidateId(clientId);
        var existing = await applications.FindByClientIdAsync(clientId);

        if (operation == "create")
        {
            if (existing is not null)
                throw new InvalidOperationException("Client already exists; use rotate or a new ID.");
            var resource = ServiceIdentityHosting.Resource(configuration);
            if (!ServiceIdentityHosting.IsAllowedClient(configuration, clientId))
                throw new InvalidOperationException("Workload MCP must be configured before provisioning.");
            var descriptor = CreateDescriptor(clientId, ReadSecret(),
                configuration.GetSection("ServiceIdentity:Provision:Scopes").Get<string[]>() ?? [], resource);
            await applications.CreateAsync(descriptor);
        }
        else
        {
            if (existing is null)
                throw new InvalidOperationException("Client not found.");
            var id = await applications.GetIdAsync(existing) ??
                throw new InvalidOperationException("Client identifier unavailable.");
            if (operation == "rotate")
            {
                if (!await applications.HasPermissionAsync(existing, Permissions.Endpoints.Token))
                    throw new InvalidOperationException("Client is revoked; register a new client ID.");
                var secret = ReadSecret();
                ValidateSecret(secret);
                await applications.UpdateAsync(existing, secret);
            }
            else
            {
                // Keep the client record for audit and prevent reuse of its ID.
                var descriptor = new OpenIddictApplicationDescriptor();
                await applications.PopulateAsync(descriptor, existing);
                descriptor.Permissions.Clear();
                await applications.UpdateAsync(existing, descriptor);
            }
            await tokens.RevokeByApplicationIdAsync(id);
        }

        logger.LogInformation("Service client {Operation} completed for {ClientId}", operation, clientId);
    }

    private static string ReadSecret() =>
        Environment.GetEnvironmentVariable("ServiceIdentity__Provision__ClientSecret") ??
        throw new InvalidOperationException("Supply the client secret through the operator environment.");

    public static bool ValidId(string id) => !id.StartsWith("customer-", StringComparison.Ordinal) &&
        !id.StartsWith("customer_", StringComparison.Ordinal) && Regex.IsMatch(id, "^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant);

    private static void ValidateId(string id)
    {
        if (!ValidId(id))
            throw new InvalidOperationException("Client ID must be 3-64 lowercase letters, digits or ._-.");
    }

    private static void ValidateSecret(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 43 || secret.Length > 256)
            throw new InvalidOperationException("Use a randomly generated secret of at least 256 bits (43+ base64url characters).");
    }
}
