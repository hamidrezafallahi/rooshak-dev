using System.Data;
using Application.Capabilities.Content;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OnlineShop.Domain.Common;
using OnlineShop.Domain.Entities;

namespace OnlineShop.Infrastructure.Persistence;

public sealed class ArticleIntegrationStore(AppDbContext db) : IArticleIntegrationStore
{
    public IQueryable<Blog> Blogs => db.Blogs;
    public IQueryable<User> Users => db.Users;
    public IQueryable<BlogTag> BlogTags => db.BlogTags;
    public IQueryable<ArticleIntegrationLink> Links => db.Set<ArticleIntegrationLink>();
    public Task<bool> IsManagedAsync(int blogId, CancellationToken ct) => Links.AnyAsync(x => x.BlogId == blogId, ct);
    public void Add(Blog blog) => db.Blogs.Add(blog);
    public void Add(ArticleIntegrationLink link) => db.Set<ArticleIntegrationLink>().Add(link);
    public async Task SaveAsync(CancellationToken ct) => await db.SaveChangesAsync(ct);
    public async Task<ArticleOutcome> WriteAsync(Func<Task<ArticleOutcome>> operation, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) throw new InvalidOperationException("Article ledger requires PostgreSQL.");
        var committing = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var result = await operation();
            if (result.StatusCode >= 300)
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                return result;
            }
            committing = true;
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (Conflict(ex))
        {
            db.ChangeTracker.Clear();
            return ArticleOutcome.Error(409, "concurrent_conflict_reconcile");
        }
        catch (Exception ex) when (committing && ex is NpgsqlException or OperationCanceledException or TimeoutException)
        {
            db.ChangeTracker.Clear();
            return ArticleOutcome.Error(503, "outcome_unknown");
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }
    private static bool Conflict(Exception ex)
    {
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
            if (cause is ConflictException or DbUpdateConcurrencyException ||
                cause is PostgresException pg && pg.SqlState is "40001" or "40P01" or "23505") return true;
        return false;
    }
}
