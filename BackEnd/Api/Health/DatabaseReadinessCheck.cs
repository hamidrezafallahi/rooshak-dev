using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OnlineShop.Infrastructure.Persistence;

namespace Api.Health;

/// <summary>Do not advertise a ready container when startup's legacy migration fallback failed.
/// The default health response reveals only Healthy/Unhealthy, never connection or schema details.</summary>
public sealed class DatabaseReadinessCheck(IServiceScopeFactory scopes) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var shop = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await Ready(shop, cancellationToken))
                return HealthCheckResult.Unhealthy("Shop database not ready.");
            var identity = scope.ServiceProvider.GetService<ServiceIdentityDbContext>();
            if (identity is not null && !await Ready(identity, cancellationToken))
                return HealthCheckResult.Unhealthy("Identity database not ready.");
            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("Database readiness timed out.");
        }
        catch (Exception)
        {
            // Do not surface database exception/connection details in the probe.
            return HealthCheckResult.Unhealthy("Database readiness failed.");
        }
    }

    private static async Task<bool> Ready(DbContext db, CancellationToken ct)
        => await db.Database.CanConnectAsync(ct) && !(await db.Database.GetPendingMigrationsAsync(ct)).Any();
}
