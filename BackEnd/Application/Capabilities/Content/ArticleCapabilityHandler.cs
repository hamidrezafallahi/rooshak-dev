using Application.Common.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OnlineShop.Domain.Entities;
using static Application.Capabilities.Content.ArticleValidation;

namespace Application.Capabilities.Content;

public sealed class ArticleCapabilityHandler(IArticleIntegrationStore store, IBlogContentQualityService quality, IConfiguration config) :
    IRequestHandler<CreateArticleDraft, ArticleOutcome>, IRequestHandler<PublishArticleDraft, ArticleOutcome>,
    IRequestHandler<GetArticleIntegrationHealth, ArticleOutcome>, IRequestHandler<GetArticleOperation, ArticleOutcome>
{
    private bool Enabled(ArticleBinding binding) => config.GetValue<bool>("ContentIntegration:Enabled") &&
        config.GetValue<bool>("AgentInterface:ServiceEnabled") && Identifier(binding.ClientId) &&
        config.GetValue<bool>($"ServiceIdentity:WorkloadMcpClients:{binding.ClientId}") &&
        binding.Resource.Length <= 500 && binding.Resource == ArticleApprovalAuthority.Resource(config);
    private bool Publishing => config.GetValue<bool>("ContentIntegration:PublishEnabled") &&
        config.GetValue<bool>("ContentIntegration:DelegatedApprovalEnabled");
    private int Author(string client) => config.GetValue<int>($"ContentIntegration:Authors:{client}");
    private Task<bool> IsAuthor(int id, CancellationToken ct) => store.Users.AnyAsync(u =>
        u.Id == id && u.IsActive && !u.IsDeleted && u.Role.IsActive && !u.Role.IsDeleted &&
        (u.Role.RoleName == "ContentEditor" || u.Role.RoleName == "Admin" || u.Role.RoleName == "SuperAdmin"), ct);
    private IQueryable<ArticleIntegrationLink> Owned(ArticleBinding b) => store.Links.Where(x =>
        x.ClientId == b.ClientId && x.Resource == b.Resource);
    private Task<ArticleIntegrationLink?> ByKey(ArticleBinding b, string key, CancellationToken ct) =>
        Owned(b).Include(x => x.Blog).SingleOrDefaultAsync(x => x.DraftKey == key || x.PublishKey == key, ct);
    private static ArticleOutcome NotFound() => ArticleOutcome.Error(404, "not_found");
    private static ArticleOutcome Conflict(string error) => ArticleOutcome.Error(409, error);
    private static ArticleOutcome Invalid(string error) => ArticleOutcome.Error(422, error);
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private async Task<bool> Unchanged(ArticleIntegrationLink link, CancellationToken ct) =>
        !link.Blog.IsDeleted && Snapshot(link.Blog) == link.SnapshotHash &&
        !await store.BlogTags.AnyAsync(t => t.BlogId == link.BlogId && !t.IsDeleted, ct);
    private async Task<ArticleOutcome> Receipt(ArticleIntegrationLink link, CancellationToken ct)
    {
        var published = link.PublishedUnix.HasValue;
        var unchanged = await Unchanged(link, ct);
        var status = !unchanged || link.Blog.IsActive != published ||
            (!published && link.ImportedBlogVersion != ArticleApprovalAuthority.BlogVersion(link.Blog)) ||
            (published && link.PublishedUrl != ArticleApprovalAuthority.PublicUrl(config, link.Blog))
            ? "changed" : published ? "published" : "draft";
        return ArticleOutcome.Ok(new
        {
            id = link.BlogId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            protocol = Protocol, status, url = status == "published" ? link.PublishedUrl : null,
            client_id = link.ClientId, content_id = link.ExternalId, revision = link.Revision,
            intent_id = link.IntentId, content_hash = link.ContentHash, snapshot_hash = link.SnapshotHash,
            draft_version = link.ImportedBlogVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            external_approval_id = link.ExternalApprovalId, draft_key = link.DraftKey, publish_key = link.PublishKey,
            approved_until = link.ApprovalExpiresUnix is long expiry ? (DateTimeOffset?)DateTimeOffset.FromUnixTimeSeconds(expiry) : null,
            published_at = link.PublishedUnix is long time ? (DateTimeOffset?)DateTimeOffset.FromUnixTimeSeconds(time) : null
        });
    }

    public async Task<ArticleOutcome> Handle(CreateArticleDraft request, CancellationToken ct)
    {
        if (!Enabled(request.Binding)) return NotFound();
        if (!Key(request.Key, "draft-")) return Invalid("invalid_idempotency_key");
        ArticleDraftInput input;
        try { input = NormalizeDraft(request.Input); }
        catch (ArgumentException) { return Invalid("invalid_article_contract_or_html"); }
        var hash = Digest(input);
        return await store.WriteAsync(async () =>
        {
            if (!Enabled(request.Binding)) return NotFound();
            var prior = await ByKey(request.Binding, request.Key, ct);
            if (prior is not null)
                return prior.DraftKey == request.Key && prior.RequestHash == hash
                    ? await Receipt(prior, ct) : Conflict("idempotency_key_reused");
            if (await Owned(request.Binding).AnyAsync(x => x.ExternalId == input.ContentId && x.Revision == input.Revision, ct))
                return Conflict("revision_already_exists");
            var author = Author(request.Binding.ClientId);
            if (author <= 0 || !await IsAuthor(author, ct)) return ArticleOutcome.Error(403, "author_not_configured");
            var blog = ToBlog(input, author);
            if (await store.Blogs.AnyAsync(b => b.Slug == blog.Slug, ct)) return Conflict("slug_exists");
            var verdict = await quality.ValidateAsync(Quality(blog), ct);
            if (!verdict.IsValid) return new ArticleOutcome(422, new { error = "content_quality", errors = verdict.Errors });
            store.Add(blog);
            await store.SaveAsync(ct);
            var link = ArticleIntegrationLink.Create(blog, request.Binding.ClientId, request.Binding.Resource,
                input.ContentId!, input.Revision, input.IntentId!, input.ContentHash!, Snapshot(blog), hash,
                request.Key, ArticleApprovalAuthority.BlogVersion(blog));
            store.Add(link);
            await store.SaveAsync(ct);
            return new ArticleOutcome(201, (await Receipt(link, ct)).Payload);
        }, ct);
    }
    public async Task<ArticleOutcome> Handle(PublishArticleDraft request, CancellationToken ct)
    {
        if (!Enabled(request.Binding)) return NotFound();
        if (!Publishing) return ArticleOutcome.Error(403, "publication_disabled");
        if (!Key(request.Key, "publish-") || request.BlogId <= 0 || request.Input is null)
            return Invalid("invalid_publish_request");
        return await store.WriteAsync(async () =>
        {
            var link = await Owned(request.Binding).Include(x => x.Blog)
                .SingleOrDefaultAsync(x => x.BlogId == request.BlogId, ct);
            if (link is null) return NotFound();
            var input = request.Input;
            if (input.Revision != link.Revision || input.ContentHash != link.ContentHash ||
                input.SnapshotHash != link.SnapshotHash || input.IntentId != link.IntentId ||
                input.ClientId != link.ClientId) return Conflict("revision_changed");
            var prior = await ByKey(request.Binding, request.Key, ct);
            if (prior is not null)
                return prior.Id == link.Id && prior.PublishKey == request.Key
                    ? await Receipt(link, ct) : Conflict("idempotency_key_reused");
            if (link.Blog.IsActive || link.PublishedUnix.HasValue || !await Unchanged(link, ct))
                return Conflict("revision_changed");
            var destination = ArticleApprovalAuthority.PublicUrl(config, link.Blog);
            if (destination is null) return ArticleOutcome.Error(503, "public_url_not_configured");
            if (!ArticleApprovalAuthority.Verify(config, link, request.Key, input.Approval, Now(), destination, out _))
                return ArticleOutcome.Error(403, "invalid_signed_approval");
            var approval = input.Approval!;
            if (await Owned(request.Binding).AnyAsync(x => x.ExternalApprovalId == approval.ApprovalId, ct))
                return Conflict("approval_already_used");
            if (Author(link.ClientId) != link.Blog.AuthorId || !await IsAuthor(link.Blog.AuthorId, ct))
                return ArticleOutcome.Error(403, "author_not_configured");
            var verdict = await quality.ValidateAsync(Quality(link.Blog, link.BlogId), ct);
            if (!verdict.IsValid) return new ArticleOutcome(422, new { error = "content_quality", errors = verdict.Errors });
            var now = Now();
            if (!Enabled(request.Binding) || !Publishing ||
                !ArticleApprovalAuthority.Verify(config, link, request.Key, approval, now, destination, out var signatureHash))
                return ArticleOutcome.Error(403, "invalid_signed_approval");
            link.RecordPublication(request.Key, destination, approval.ApprovalId!, approval.ApproverId!,
                approval.KeyId!, signatureHash, approval.PolicyRevision, approval.ExpiresAt, now);
            await store.SaveAsync(ct);
            return await Receipt(link, ct);
        }, ct);
    }
    public async Task<ArticleOutcome> Handle(GetArticleOperation request, CancellationToken ct)
    {
        if (!Enabled(request.Binding)) return NotFound();
        if (!OperationKey(request.Key)) return Invalid("invalid_operation_key");
        var link = await ByKey(request.Binding, request.Key, ct);
        return link is null ? NotFound() : await Receipt(link, ct);
    }
    public async Task<ArticleOutcome> Handle(GetArticleIntegrationHealth request, CancellationToken ct)
    {
        if (!Enabled(request.Binding)) return NotFound();
        _ = await store.Links.AsNoTracking().AnyAsync(ct);
        var author = Author(request.Binding.ClientId);
        return ArticleOutcome.Ok(new
        {
            ok = true, protocol = Protocol, site_label = "Rooshak", scopes = request.Scopes,
            draft_configured = author > 0 && await IsAuthor(author, ct),
            publish_enabled = Publishing, approval_mode = "signed_v1",
            approval_key_id = ArticleApprovalAuthority.KeyId(config, request.Binding.ClientId), media_supported = false
        });
    }
}
