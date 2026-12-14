using Casazen.Core.Entities;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class PropertySafetyChecklistConfiguration : IEntityTypeConfiguration<PropertySafetyChecklist>
{
    public void Configure(EntityTypeBuilder<PropertySafetyChecklist> entity)
    {
        entity.HasOne(c => c.Property)
            .WithOne()
            .HasForeignKey<PropertySafetyChecklist>(c => c.PropertyId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(c => c.PropertyId).IsUnique();
        entity.HasOne<Org>().WithMany().HasForeignKey(c => c.OrgId)
            .OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(c => c.OrgId);
        entity.HasMany(c => c.Items)
            .WithOne(i => i.Checklist)
            .HasForeignKey(i => i.ChecklistId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PropertySafetyChecklistItemConfiguration : IEntityTypeConfiguration<PropertySafetyChecklistItem>
{
    public void Configure(EntityTypeBuilder<PropertySafetyChecklistItem> entity)
    {
        entity.HasIndex(i => new { i.ChecklistId, i.Code }).IsUnique();
        entity.HasOne(i => i.EvidenceDocument)
            .WithMany()
            .HasForeignKey(i => i.EvidenceDocumentId)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasIndex(i => i.EvidenceDocumentId);
        entity.HasOne<Org>().WithMany().HasForeignKey(i => i.OrgId)
            .OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(i => i.OrgId);
    }
}
