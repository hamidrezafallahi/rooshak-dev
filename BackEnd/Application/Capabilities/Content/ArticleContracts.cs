using System.Text.Json.Serialization;
using MediatR;
using OnlineShop.Domain.Entities;

namespace Application.Capabilities.Content;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArticleLocalized(
    string? Title, string? Intro, string? Body, string? Conclusion,
    string? Excerpt,
    [property: JsonPropertyName("meta_description")] string? MetaDescription,
    [property: JsonPropertyName("meta_keywords")] string? MetaKeywords);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArticleTranslations(ArticleLocalized? Fa, ArticleLocalized? En);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArticleDraftInput(
    string? Protocol, string? Status, string? Slug,
    [property: JsonPropertyName("content_id")] string? ContentId, int Revision,
    [property: JsonPropertyName("intent_id")] string? IntentId,
    [property: JsonPropertyName("content_hash")] string? ContentHash,
    ArticleTranslations? Translations);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ArticleRevisionInput(
    int Revision,
    [property: JsonPropertyName("content_hash")] string? ContentHash,
    [property: JsonPropertyName("snapshot_hash")] string? SnapshotHash,
    [property: JsonPropertyName("intent_id")] string? IntentId,
    [property: JsonPropertyName("client_id")] string? ClientId,
    [property: JsonPropertyName("approval")] SignedArticleApproval? Approval = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SignedArticleApproval(
    [property: JsonPropertyName("key_id")] string? KeyId,
    [property: JsonPropertyName("approval_id")] string? ApprovalId,
    [property: JsonPropertyName("approver_id")] string? ApproverId,
    [property: JsonPropertyName("policy_revision")] int PolicyRevision,
    [property: JsonPropertyName("draft_version")] string? DraftVersion,
    [property: JsonPropertyName("issued_at")] long IssuedAt,
    [property: JsonPropertyName("expires_at")] long ExpiresAt,
    [property: JsonPropertyName("signature")] string? Signature);

public sealed record ArticleOutcome(int StatusCode, object Payload)
{
    public static ArticleOutcome Error(int status, string code) => new(status, new { error = code });
    public static ArticleOutcome Ok(object data) => new(200, data);
}

// The API derives this binding from the validated workload principal and exact resource.
public sealed record ArticleBinding(string ClientId, string Resource);
public sealed record CreateArticleDraft(ArticleBinding Binding, string Key, ArticleDraftInput Input) : IRequest<ArticleOutcome>;
public sealed record PublishArticleDraft(ArticleBinding Binding, string Key, int BlogId, ArticleRevisionInput Input) : IRequest<ArticleOutcome>;
public sealed record GetArticleIntegrationHealth(ArticleBinding Binding, string[] Scopes) : IRequest<ArticleOutcome>;
public sealed record GetArticleOperation(ArticleBinding Binding, string Key) : IRequest<ArticleOutcome>;

public interface IManagedArticleGuard
{
    Task<bool> IsManagedAsync(int blogId, CancellationToken ct);
}

public interface IArticleIntegrationStore : IManagedArticleGuard
{
    IQueryable<Blog> Blogs { get; }
    IQueryable<User> Users { get; }
    IQueryable<BlogTag> BlogTags { get; }
    IQueryable<ArticleIntegrationLink> Links { get; }
    void Add(Blog blog);
    void Add(ArticleIntegrationLink link);
    Task SaveAsync(CancellationToken ct);
    Task<ArticleOutcome> WriteAsync(Func<Task<ArticleOutcome>> operation, CancellationToken ct);
}
