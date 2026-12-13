using System.Data;
using Application.Capabilities.Customer;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace OnlineShop.Infrastructure.Persistence;

// PostgreSQL serializable transaction, no automatic retry of mutations. A stale snapshot
// or a competing MCP writer returns conflict; uncertain commit must be reconciled by read.
public sealed class CustomerCartTransaction(AppDbContext db) : ICustomerCartTransaction
{
    public async Task<CartResult> RunAsync(Func<CancellationToken, Task<CartResult>> operation, bool write, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) throw new InvalidOperationException("Customer cart requires PostgreSQL transaction semantics.");
        var commitStarted = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var result = await operation(ct);
            if (result.Error != null)
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                return result;
            }
            commitStarted = true;
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (IsConflict(ex))
        {
            db.ChangeTracker.Clear();
            return new("cart_conflict", null);
        }
        catch (Exception ex) when (write && commitStarted && ex is NpgsqlException or OperationCanceledException or TimeoutException)
        {
            db.ChangeTracker.Clear();
            return new("outcome_unknown", null);
        }
    }

    public async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> operation, Func<string, T> failure, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) throw new InvalidOperationException("Checkout requires PostgreSQL transaction semantics.");
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            var result = await operation(ct);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (IsConflict(ex))
        {
            db.ChangeTracker.Clear();
            return failure("checkout_conflict");
        }
    }

    public async Task<OrderCreationResult> CreateOrderAsync(Func<CancellationToken, Task<OrderCreationResult>> operation, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) throw new InvalidOperationException("Order creation requires PostgreSQL transaction semantics.");
        var committing = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var result = await operation(ct);
            if (result.Error != null)
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                return result;
            }
            committing = true;
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (IsConflict(ex))
        {
            db.ChangeTracker.Clear();
            return new("checkout_conflict", null);
        }
        catch (Exception ex) when (committing && ex is NpgsqlException or OperationCanceledException or TimeoutException)
        {
            db.ChangeTracker.Clear();
            return new("outcome_unknown", null);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<T> WriteAsync<T>(Func<CancellationToken, Task<T>> operation, Func<T, bool> success, Func<string, T> failure, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) throw new InvalidOperationException("Checkout ledger requires PostgreSQL.");
        var committing = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var result = await operation(ct);
            if (!success(result))
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                return result;
            }
            committing = true;
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (IsConflict(ex))
        {
            db.ChangeTracker.Clear();
            return failure("checkout_conflict");
        }
        catch (Exception ex) when (committing && ex is NpgsqlException or OperationCanceledException or TimeoutException)
        {
            db.ChangeTracker.Clear();
            return failure("outcome_unknown");
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private static bool IsConflict(Exception ex)
    {
        for (Exception? cause = ex; cause != null; cause = cause.InnerException)
            if (cause is DbUpdateConcurrencyException ||
                cause is PostgresException pg && pg.SqlState is "40001" or "40P01" or "23505") return true;
        return false;
    }
}
