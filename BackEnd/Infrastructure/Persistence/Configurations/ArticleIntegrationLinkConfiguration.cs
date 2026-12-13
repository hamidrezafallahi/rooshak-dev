using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OnlineShop.Domain.Entities;

namespace OnlineShop.Infrastructure.Persistence.Configurations;

public sealed class ArticleIntegrationLinkConfiguration : IEntityTypeConfiguration<ArticleIntegrationLink>
{
    public void Configure(EntityTypeBuilder<ArticleIntegrationLink> b)
    {
        b.ToTable("ArticleIntegrationLinks");
        b.HasKey(x => x.Id);
        b.Property(x => x.ClientId).HasMaxLength(128).IsRequired();
        b.Property(x => x.Resource).HasMaxLength(500).IsRequired();
        b.Property(x => x.ExternalId).HasMaxLength(128).IsRequired();
        b.Property(x => x.IntentId).HasMaxLength(128).IsRequired();
        b.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.SnapshotHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.RequestHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.DraftKey).HasMaxLength(128).IsRequired();
        b.Property(x => x.PublishKey).HasMaxLength(128);
        b.Property(x => x.PublishedUrl).HasMaxLength(800);
        b.Property(x => x.ExternalApprovalId).HasMaxLength(128);
        b.Property(x => x.ExternalApproverId).HasMaxLength(128);
        b.Property(x => x.ApprovalKeyId).HasMaxLength(64);
        b.Property(x => x.ApprovalSignatureHash).HasMaxLength(64);
        b.HasIndex(x => x.BlogId).IsUnique();
        b.HasIndex(x => new { x.ClientId, x.DraftKey }).IsUnique();
        b.HasIndex(x => new { x.ClientId, x.PublishKey }).IsUnique();
        b.HasIndex(x => new { x.ClientId, x.ExternalId, x.Revision }).IsUnique();
        b.HasIndex(x => new { x.ClientId, x.ExternalApprovalId }).IsUnique();
        b.HasOne(x => x.Blog).WithOne().HasForeignKey<ArticleIntegrationLink>(x => x.BlogId).OnDelete(DeleteBehavior.Restrict);
    }
}
