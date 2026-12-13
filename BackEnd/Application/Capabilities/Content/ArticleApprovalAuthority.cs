using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using OnlineShop.Domain.Entities;
using static Application.Capabilities.Content.ArticleValidation;

namespace Application.Capabilities.Content;

/// <summary>Only the shared, destination-bound content-approval-v2 profile. No legacy v1 or site-admin fallback.</summary>
public static class ArticleApprovalAuthority
{
    public const string Protocol = "content-approval-v2";
    public static long BlogVersion(Blog blog) => (blog.UpdatedAt?.Ticks ?? 0L) / 10L;
    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Prefix(string client) => $"ContentIntegration:ApprovalAuthorities:{client}:";
    public static string? Resource(IConfiguration config)
    {
        if (!Uri.TryCreate(config["ServiceIdentity:Issuer"], UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.AbsolutePath != "/api/service-identity/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsoluteUri != config["ServiceIdentity:Issuer"]) return null;
        return uri.GetLeftPart(UriPartial.Authority) + "/mcp/service";
    }
    public static string? PublicUrl(IConfiguration config, Blog blog)
    {
        if (!Uri.TryCreate(config["ContentIntegration:PublicBaseUrl"], UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        // The actual Rooshak storefront route is /[locale]/blog/[slug].
        return new Uri(uri, "fa/blog/" + blog.Slug).AbsoluteUri;
    }
    public static string? KeyId(IConfiguration config, string client)
    {
        if (!Identifier(client) || !config.GetValue<bool>("ContentIntegration:DelegatedApprovalEnabled") ||
            Resource(config) is null) return null;
        var id = config[Prefix(client) + "KeyId"];
        if (!Identifier(id) || id!.Length > 64) return null;
        using var key = RSA.Create();
        return LoadPublicKey(config, client, key) ? id : null;
    }
    private static bool LoadPublicKey(IConfiguration config, string client, RSA key)
    {
        var pem = config[Prefix(client) + "PublicKeyPem"];
        if (string.IsNullOrWhiteSpace(pem) || pem.Length > 8192 ||
            !pem.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal) ||
            pem.Contains("PRIVATE KEY", StringComparison.Ordinal)) return false;
        try { key.ImportFromPem(pem); return key.KeySize is >= 2048 and <= 4096; }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException) { return false; }
    }
    // Same exact LF order as Studio approval.ts, including exact public URL; no terminal LF.
    public static byte[] Message(ArticleIntegrationLink link, string publishKey, SignedArticleApproval approval, string publicUrl)
        => Encoding.UTF8.GetBytes(string.Join("\n", new[] {
            Protocol, link.Resource, link.ClientId, N(link.BlogId), link.ExternalId, N(link.Revision),
            link.IntentId, link.ContentHash, link.SnapshotHash, link.DraftKey, publishKey,
            approval.DraftVersion, approval.ApprovalId, approval.ApproverId, N(approval.PolicyRevision),
            N(approval.IssuedAt), N(approval.ExpiresAt), approval.KeyId, publicUrl
        }));
    public static bool Verify(IConfiguration config, ArticleIntegrationLink link, string publishKey,
        SignedArticleApproval? approval, long now, string destination, out string signatureHash)
    {
        signatureHash = "";
        var keyId = KeyId(config, link.ClientId);
        if (Resource(config) != link.Resource || PublicUrl(config, link.Blog) != destination ||
            approval is null || keyId is null || approval.KeyId != keyId ||
            !Identifier(approval.ApprovalId) || !Identifier(approval.ApproverId) ||
            approval.PolicyRevision <= 0 || approval.DraftVersion != N(link.ImportedBlogVersion) ||
            link.ImportedBlogVersion != BlogVersion(link.Blog) || !Key(publishKey, "publish-") ||
            approval.Signature is null || approval.Signature.Length is < 344 or > 684 ||
            approval.IssuedAt < now - 120 || approval.IssuedAt > now + 5 ||
            approval.ExpiresAt <= now || approval.ExpiresAt <= approval.IssuedAt ||
            approval.ExpiresAt > approval.IssuedAt + 120) return false;
        using var key = RSA.Create();
        if (!LoadPublicKey(config, link.ClientId, key)) return false;
        try
        {
            var bytes = Convert.FromBase64String(approval.Signature);
            if (Convert.ToBase64String(bytes) != approval.Signature ||
                !key.VerifyData(Message(link, publishKey, approval, destination), bytes,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return false;
            signatureHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }
}
