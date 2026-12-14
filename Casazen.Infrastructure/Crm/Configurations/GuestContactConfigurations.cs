using Casazen.Core.Entities;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class GuestConsentRecordConfiguration : IEntityTypeConfiguration<GuestConsentRecord>
{
    public void Configure(EntityTypeBuilder<GuestConsentRecord> entity)
    {
        entity.HasOne(r => r.Guest)
            .WithMany()
            .HasForeignKey(r => r.GuestId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Org>().WithMany().HasForeignKey(r => r.OrgId)
            .OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(r => r.OrgId);
        entity.HasIndex(r => new { r.GuestId, r.Purpose, r.RecordedAt });
    }
}

internal sealed class GuestContactConfiguration : IEntityTypeConfiguration<GuestContact>
{
    public void Configure(EntityTypeBuilder<GuestContact> entity)
    {
        entity.HasOne<Org>().WithMany().HasForeignKey(c => c.OrgId).OnDelete(DeleteBehavior.Restrict);

        entity.HasOne<GuestCrmProfile>().WithMany().HasForeignKey(c => c.GuestCrmProfileId).OnDelete(DeleteBehavior.Cascade);

        entity.HasOne<Guest>().WithMany().HasForeignKey(c => c.GuestId).OnDelete(DeleteBehavior.SetNull);

        entity.HasIndex(c => new { c.OrgId, c.Channel, c.ValueHash })
            .IsUnique()
            .HasDatabaseName("UIX_GuestContacts_OrgId_Channel_ValueHash");
        entity.HasIndex(c => new { c.OrgId, c.GuestCrmProfileId })
            .HasDatabaseName("IX_GuestContacts_OrgId_GuestCrmProfileId");
        entity.HasIndex(c => new { c.OrgId, c.IsSuppressed })
            .HasDatabaseName("IX_GuestContacts_OrgId_IsSuppressed");
    }
}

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
