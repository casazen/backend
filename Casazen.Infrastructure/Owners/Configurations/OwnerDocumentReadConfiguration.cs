using Casazen.Core.Entities;
using Casazen.Core.Owners.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Owners.Configurations;

internal sealed class OwnerDocumentReadConfiguration : IEntityTypeConfiguration<OwnerDocumentRead>
{
    public void Configure(EntityTypeBuilder<OwnerDocumentRead> entity)
    {
        entity.HasOne<OwnerDocument>().WithMany().HasForeignKey(r => r.OwnerDocumentId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<OwnerDocumentVersion>().WithMany().HasForeignKey(r => r.OwnerDocumentVersionId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(r => new { r.OwnerDocumentVersionId, r.OwnerUserId }).IsUnique();
        entity.HasIndex(r => new { r.OrgId, r.OwnerDocumentId });
    }
}
