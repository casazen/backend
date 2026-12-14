using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class MarketingSocialPostConfiguration : IEntityTypeConfiguration<MarketingSocialPost>
{
    public const string PendingIndexName = "IX_MarketingSocialPosts_AssetId_Pending";

    public void Configure(EntityTypeBuilder<MarketingSocialPost> entity)
    {
        // One pending publication per content: a double click or two tabs cannot post it twice, and the content stays frozen until it leaves.
        entity.HasIndex(p => p.AssetId)
            .IsUnique()
            .HasFilter($"\"Status\" IN ({(int)SocialPostStatus.Scheduled}, {(int)SocialPostStatus.Publishing})")
            .HasDatabaseName(PendingIndexName);
        entity.Property(p => p.ProgressJson).HasDefaultValueSql("'{}'::jsonb");
    }
}
