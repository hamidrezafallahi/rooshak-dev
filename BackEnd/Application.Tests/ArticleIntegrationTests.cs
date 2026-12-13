using Application.Capabilities.Content;
using Application.Commands;
using Application.Queries;
using Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using OnlineShop.Domain.Entities;
using OnlineShop.Infrastructure.Persistence;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Application.Tests;

public sealed class ArticleIntegrationTests
{
    private static ArticleDraftInput Draft(string suffix) => new("content-article-v2", "draft", "fixture-" + suffix,
        "content-" + suffix, 1, "intent-" + suffix, new string('a', 64),
        new ArticleTranslations(new ArticleLocalized("عنوان آزمایشی", "<p>" + new string('ا', 90) + "</p>",
            "<h2>سوالات متداول</h2><p>" + new string('ب', 550) + "</p><p><a href=\"/products/test\">محصول</a></p>",
            "<p>" + new string('ج', 70) + "</p>", "خلاصه", new string('د', 90), "نمونه,آزمایش,محتوا"), null));

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<p onclick=\"alert(1)\">x</p>")]
    [InlineData("<a href=\"https://example.test/a\">x</a>")]
    [InlineData("<img src=\"/image\" />")]
    public void Strict_html_rejects_unsafe_or_unsupported_markup(string html) =>
        Assert.Throws<ArgumentException>(() => ArticleValidation.StrictHtml(html, 1000));

    [Fact]
    public void Normalized_contract_maps_to_existing_inactive_blog_and_hashes_revision()
    {
        var input = ArticleValidation.NormalizeDraft(Draft("mapping"));
        var blog = ArticleValidation.ToBlog(input, 19);
        Assert.False(blog.IsActive);
        Assert.Equal(19, blog.AuthorId);
        Assert.Equal(input.Translations!.Fa!.Body, blog.ContentFa);
        Assert.Equal("", blog.ContentEn);
        Assert.Equal("", blog.ThumbnailFile);
        var hash = ArticleValidation.Snapshot(blog);
        blog.Update(19, titleFa: "عنوان تغییر یافته");
        Assert.NotEqual(hash, ArticleValidation.Snapshot(blog));
        Assert.Throws<ArgumentException>(() => ArticleValidation.NormalizeDraft(input with { Status = "published" }));
    }

    [Fact]
    public async Task PostgreSQL_draft_receipt_approval_binding_and_legacy_fences()
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
        var connection = Environment.GetEnvironmentVariable("ROOSHAK_ARTICLE_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Run the isolated article CI database.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Contains(parsed.Host, new[] { "127.0.0.1", "localhost" });
        Assert.Equal("rooshak_article_ci", parsed.Database);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options;
        var suffix = Guid.NewGuid().ToString("N");
        int author;
        await using (var db = new AppDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            // The test database is disposable. Apply the committed DDL over the pre-07 shop shape.
            await using var ddl = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("DROP TABLE \"ArticleIntegrationLinks\"");
            var migration = new global::Infrastructure.Migrations.ArticleIntegrationLedger();
            var reviewSql = db.GetService<IMigrator>().GenerateScript("20261213080000_ManagedCheckoutPayment",
                "20261213090000_ArticleIntegrationLedger", MigrationsSqlGenerationOptions.Idempotent);
            Assert.Contains("ArticleIntegrationLinks", reviewSql);
            var output = Environment.GetEnvironmentVariable("ROOSHAK_ARTICLE_MIGRATION_SQL_PATH");
            if (!string.IsNullOrWhiteSpace(output)) await File.WriteAllTextAsync(output, reviewSql);
            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, db.Model))
                await db.Database.ExecuteSqlRawAsync(command.CommandText);
            await ddl.CommitAsync();
        }
        await using (var db = new AppDbContext(options))
        {
            var user = User.Create("article-" + suffix, "article-" + suffix + "@example.test", "09000000008", "");
            user.ChangePassword("fixture-only", 1);
            user.SetRole(await db.Roles.SingleAsync(r => r.Id == 5), 1);
            db.Users.Add(user);
            await db.SaveChangesAsync();
            author = user.Id;
        }
        using var rsa = RSA.Create(2048);
        const string client = "studio-test", resource = "https://api.rooshak.example.test/mcp/service";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ContentIntegration:Enabled"] = "true",
            ["ContentIntegration:PublishEnabled"] = "true",
            ["ContentIntegration:DelegatedApprovalEnabled"] = "true",
            ["AgentInterface:ServiceEnabled"] = "true",
            ["ServiceIdentity:Issuer"] = "https://api.rooshak.example.test/api/service-identity/",
            ["ServiceIdentity:WorkloadMcpClients:" + client] = "true",
            ["ServiceIdentity:WorkloadMcpClients:other-studio"] = "true",
            ["ContentIntegration:PublicBaseUrl"] = "https://rooshak.example.test/",
            ["ContentIntegration:Authors:" + client] = author.ToString(),
            ["ContentIntegration:ApprovalAuthorities:" + client + ":KeyId"] = "fixture-rsa",
            ["ContentIntegration:ApprovalAuthorities:" + client + ":PublicKeyPem"] = rsa.ExportSubjectPublicKeyInfoPem()
        }).Build();
        var binding = new ArticleBinding(client, resource);
        var draft = Draft(suffix);
        var draftKey = "draft-" + suffix;
        var publishKey = "publish-" + suffix;
        ArticleCapabilityHandler Handler(AppDbContext db) =>
            new(new ArticleIntegrationStore(db), new BlogContentQualityService(new BlogRepository(db)), config);
        async Task<ArticleOutcome> Create(string key, ArticleDraftInput input)
        {
            await using var db = new AppDbContext(options);
            return await Handler(db).Handle(new CreateArticleDraft(binding, key, input), default);
        }
        async Task<ArticleOutcome> Status(ArticleBinding actor, string key)
        {
            await using var db = new AppDbContext(options);
            return await Handler(db).Handle(new GetArticleOperation(actor, key), default);
        }
        var first = await Create(draftKey, draft);
        Assert.Equal(201, first.StatusCode);
        var receipt = JsonSerializer.SerializeToElement(first.Payload);
        Assert.Equal("draft", receipt.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("url").ValueKind);
        var articleId = int.Parse(receipt.GetProperty("id").GetString()!);
        Assert.Equal(200, (await Create(draftKey, draft)).StatusCode);
        Assert.Equal(409, (await Create(draftKey, draft with { Revision = 2 })).StatusCode);
        Assert.Equal(409, (await Create("draft-other-" + suffix, draft)).StatusCode);
        Assert.Equal(404, (await Status(new ArticleBinding("other-studio", resource), draftKey)).StatusCode);
        Assert.Equal(404, (await Status(binding with { Resource = "https://luca.example.test/mcp/service" }, draftKey)).StatusCode);
        Assert.Equal(200, (await Status(binding, draftKey)).StatusCode);

        ArticleIntegrationLink link;
        await using (var db = new AppDbContext(options))
        {
            var store = new ArticleIntegrationStore(db);
            link = await store.Links.Include(x => x.Blog).SingleAsync(x => x.BlogId == articleId);
            Assert.False(link.Blog.IsActive);
            Assert.Equal(1, await store.Links.CountAsync(x => x.ClientId == client && x.ExternalId == draft.ContentId));
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, author.ToString()), new Claim(ClaimTypes.Role, "Admin")
                }, "fixture"))
            };
            var repo = new BlogRepository(db);
            var legacy = new BlogCommandHandler(repo, new BlogContentQualityService(repo),
                new HttpContextAccessor { HttpContext = http }, null!, new EfUnitOfWork(db), store);
            Assert.False((await legacy.Handle(new ActiveBlogCommand { Id = articleId, IsActive = true }, default)).IsSuccess);
            Assert.False((await legacy.Handle(new UpdateBlogCommand { Id = articleId, TitleFa = "change" }, default)).IsSuccess);
            var reader = new BlogQueryHandler(repo, null!);
            Assert.False((await reader.Handle(new GetBlogByIdQuery { Id = articleId }, default)).IsSuccess);
            Assert.True((await reader.Handle(new GetBlogByIdQuery { Id = articleId, IncludeInactive = true }, default)).IsSuccess);
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fields = new SignedArticleApproval("fixture-rsa", "approval-" + suffix, "human-fixture", 1,
            receipt.GetProperty("draft_version").GetString(), now, now + 90, null);
        var url = "https://rooshak.example.test/fa/blog/" + draft.Slug;
        // Independent expected canonical string matches Studio approval.ts, not the server helper.
        string Sign(string target, SignedArticleApproval a, string audience = resource) =>
            Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(string.Join("\n", new[]
            {
                "content-approval-v2", audience, client, articleId.ToString(), draft.ContentId, "1",
                draft.IntentId, draft.ContentHash, link.SnapshotHash, draftKey, publishKey, a.DraftVersion,
                a.ApprovalId, a.ApproverId, a.PolicyRevision.ToString(), a.IssuedAt.ToString(),
                a.ExpiresAt.ToString(), a.KeyId, target
            })), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var input = new ArticleRevisionInput(1, draft.ContentHash, link.SnapshotHash, draft.IntentId, client);
        async Task<ArticleOutcome> Publish(ArticleRevisionInput revision)
        {
            await using var db = new AppDbContext(options);
            return await Handler(db).Handle(new PublishArticleDraft(binding, publishKey, articleId, revision), default);
        }
        Assert.Equal(403, (await Publish(input)).StatusCode);
        Assert.Equal(403, (await Publish(input with { Approval = fields with { Signature = Sign("https://luca.example.test/fa/blog/" + draft.Slug, fields) } })).StatusCode);
        Assert.Equal(403, (await Publish(input with { Approval = fields with { Signature = Sign(url, fields, "https://api.luca.example.test/mcp/service") } })).StatusCode);
        var stale = fields with { IssuedAt = now - 60, ExpiresAt = now - 1 };
        Assert.Equal(403, (await Publish(input with { Approval = stale with { Signature = Sign(url, stale) } })).StatusCode);
        var approved = input with { Approval = fields with { Signature = Sign(url, fields) } };
        Assert.Equal(409, (await Publish(approved with { Revision = 2 })).StatusCode);
        config["ContentIntegration:PublishEnabled"] = "false";
        Assert.Equal(403, (await Publish(approved)).StatusCode);
        config["ContentIntegration:PublishEnabled"] = "true";
        var published = await Publish(approved);
        Assert.Equal(200, published.StatusCode);
        var result = JsonSerializer.SerializeToElement(published.Payload);
        Assert.Equal("published", result.GetProperty("status").GetString());
        Assert.Equal(url, result.GetProperty("url").GetString());
        Assert.Equal(fields.ApprovalId, result.GetProperty("external_approval_id").GetString());
        Assert.Equal(200, (await Publish(approved)).StatusCode);
        Assert.Equal("published", JsonSerializer.SerializeToElement((await Status(binding, publishKey)).Payload).GetProperty("status").GetString());
        await using (var db = new AppDbContext(options))
        {
            Assert.True((await db.Blogs.SingleAsync(x => x.Id == articleId)).IsActive);
            Assert.Single(await db.Set<ArticleIntegrationLink>().Where(x => x.BlogId == articleId).ToListAsync());
        }
    }
}
