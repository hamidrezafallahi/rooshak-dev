namespace OnlineShop.Domain.Entities;

/// <summary>Permanent workload ownership, imported revision and publication receipt.
/// Blog uses the existing domain; this ledger binds the service actor, resource and immutable intent.</summary>
public sealed class ArticleIntegrationLink
{
    private ArticleIntegrationLink() { }
    public int Id { get; private set; }
    public int BlogId { get; private set; }
    public Blog Blog { get; private set; } = null!;
    public string ClientId { get; private set; } = null!;
    public string Resource { get; private set; } = null!;
    public string ExternalId { get; private set; } = null!;
    public int Revision { get; private set; }
    public string IntentId { get; private set; } = null!;
    public string ContentHash { get; private set; } = null!;
    public string SnapshotHash { get; private set; } = null!;
    public string RequestHash { get; private set; } = null!;
    public string DraftKey { get; private set; } = null!;
    public long ImportedBlogVersion { get; private set; }
    public string? PublishKey { get; private set; }
    public string? PublishedUrl { get; private set; }
    public string? ExternalApprovalId { get; private set; }
    public string? ExternalApproverId { get; private set; }
    public string? ApprovalKeyId { get; private set; }
    public string? ApprovalSignatureHash { get; private set; }
    public int? ExternalPolicyRevision { get; private set; }
    public long? ApprovalExpiresUnix { get; private set; }
    public long? PublishedUnix { get; private set; }

    public static ArticleIntegrationLink Create(Blog blog, string client, string resource, string externalId,
        int revision, string intentId, string contentHash, string snapshotHash, string requestHash, string draftKey,
        long importedBlogVersion) => new()
    {
        Blog = blog, BlogId = blog.Id, ClientId = client, Resource = resource, ExternalId = externalId,
        Revision = revision, IntentId = intentId, ContentHash = contentHash, SnapshotHash = snapshotHash,
        RequestHash = requestHash, DraftKey = draftKey, ImportedBlogVersion = importedBlogVersion
    };

    public void RecordPublication(string key, string url, string approvalId, string approverId, string keyId,
        string signatureHash, int policyRevision, long expires, long now)
    {
        if (PublishedUnix.HasValue || Blog.IsActive || Blog.IsDeleted || expires <= now || policyRevision <= 0)
            throw new InvalidOperationException("Invalid article publication state.");
        PublishKey = key;
        PublishedUrl = url;
        ExternalApprovalId = approvalId;
        ExternalApproverId = approverId;
        ApprovalKeyId = keyId;
        ApprovalSignatureHash = signatureHash;
        ExternalPolicyRevision = policyRevision;
        ApprovalExpiresUnix = expires;
        PublishedUnix = now;
        Blog.SetActive(true, 0);
    }
}
