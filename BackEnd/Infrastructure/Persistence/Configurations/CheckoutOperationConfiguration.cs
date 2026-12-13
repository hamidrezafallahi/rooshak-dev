using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OnlineShop.Domain.Entities;

namespace OnlineShop.Infrastructure.Persistence.Configurations;

public sealed class CheckoutOperationConfiguration : IEntityTypeConfiguration<CheckoutOperation>
{
    public void Configure(EntityTypeBuilder<CheckoutOperation> b)
    {
        b.ToTable("CheckoutOperations");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.ClientId).HasMaxLength(64).IsRequired();
        b.Property(x => x.GrantId).HasMaxLength(100).IsRequired();
        b.Property(x => x.Resource).HasMaxLength(500).IsRequired();
        b.Property(x => x.RequestHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.QuoteRevision).HasMaxLength(64).IsRequired();
        b.Property(x => x.CartRevision).HasMaxLength(64).IsRequired();
        b.Property(x => x.State).HasMaxLength(24).IsRequired();
        b.Property(x => x.QuoteJson).IsRequired();
        b.HasIndex(x => new { x.CustomerId, x.ClientId, x.IdempotencyKey }).IsUnique();
        b.HasIndex(x => x.OrderId).IsUnique();
        b.HasIndex(x => new { x.State, x.ReservationExpiresUnix });
        b.HasOne<Order>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
    }
}
