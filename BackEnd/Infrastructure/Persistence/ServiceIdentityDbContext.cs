using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace OnlineShop.Infrastructure.Persistence;

/// <summary>Separate OpenIddict store. Never apply its migrations through AppDbContext.</summary>
public sealed class ServiceIdentityDbContext(DbContextOptions<ServiceIdentityDbContext> options)
    : DbContext(options)
{
    public static void Configure(DbContextOptionsBuilder options, string connectionString)
    {
        options.UseNpgsql(connectionString);
        options.UseOpenIddict();
    }
}

public sealed class ServiceIdentityDesignTimeFactory : IDesignTimeDbContextFactory<ServiceIdentityDbContext>
{
    public ServiceIdentityDbContext CreateDbContext(string[] args)
    {
        // Explicit dedicated local/test database; never silently use the shop connection.
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__ServiceIdentity");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__ServiceIdentity explicitly.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        if (string.IsNullOrWhiteSpace(parsed.Database))
            throw new InvalidOperationException("A dedicated identity database name is required.");
        var options = new DbContextOptionsBuilder<ServiceIdentityDbContext>();
        ServiceIdentityDbContext.Configure(options, connection);
        return new ServiceIdentityDbContext(options.Options);
    }
}
