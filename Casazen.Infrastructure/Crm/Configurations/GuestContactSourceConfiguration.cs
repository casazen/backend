using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class GuestContactSourceConfiguration : IEntityTypeConfiguration<GuestContactSource>
{
    public const string GuestIndexName = "UIX_GuestContactSources_GuestContactId_GuestId";

    public const string PropertyIndexName = "UIX_GuestContactSources_GuestContactId_PropertyId";

    public void Configure(EntityTypeBuilder<GuestContactSource> entity)
    {
        entity.ToTable(table => table.HasCheckConstraint(
            "CK_GuestContactSources_GuestOrProperty",
            """num_nonnulls("GuestId", "PropertyId") = 1"""));

        entity.HasOne<Org>().WithMany().HasForeignKey(s => s.OrgId).OnDelete(DeleteBehavior.Restrict);

        entity.HasOne<GuestContact>().WithMany().HasForeignKey(s => s.GuestContactId).OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<Guest>().WithMany().HasForeignKey(s => s.GuestId).OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<Property>().WithMany().HasForeignKey(s => s.PropertyId).OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(s => new { s.GuestContactId, s.GuestId })
            .IsUnique()
            .HasFilter("\"GuestId\" IS NOT NULL")
            .HasDatabaseName(GuestIndexName);
        entity.HasIndex(s => new { s.GuestContactId, s.PropertyId })
            .IsUnique()
            .HasFilter("\"PropertyId\" IS NOT NULL")
            .HasDatabaseName(PropertyIndexName);
        entity.HasIndex(s => s.GuestId).HasDatabaseName("IX_GuestContactSources_GuestId");
        entity.HasIndex(s => s.PropertyId).HasDatabaseName("IX_GuestContactSources_PropertyId");
        entity.HasIndex(s => s.OrgId).HasDatabaseName("IX_GuestContactSources_OrgId");
    }
}
