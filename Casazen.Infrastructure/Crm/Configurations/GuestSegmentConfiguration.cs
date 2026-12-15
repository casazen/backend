using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class GuestSegmentConfiguration : IEntityTypeConfiguration<GuestSegment>
{
    public const string SystemKeyIndexName = "IX_GuestSegments_OrgId_SystemKey";

    public void Configure(EntityTypeBuilder<GuestSegment> entity)
    {
        // Two tabs that open the groups page at once create the system groups together: the index makes the second insert a no-op.
        entity.HasIndex(s => new { s.OrgId, s.SystemKey })
            .IsUnique()
            .HasFilter("\"SystemKey\" IS NOT NULL")
            .HasDatabaseName(SystemKeyIndexName);
    }
}
