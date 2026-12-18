using Casazen.Core.Entities;
using Casazen.Core.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Identity.Configurations;

internal sealed class IdentityVerificationRegisterEntryConfiguration : IEntityTypeConfiguration<IdentityVerificationRegisterEntry>
{
    public void Configure(EntityTypeBuilder<IdentityVerificationRegisterEntry> entity)
    {
        entity.HasOne<Org>().WithMany().HasForeignKey(e => e.OrgId).OnDelete(DeleteBehavior.Restrict);

        entity.HasIndex(e => new { e.OrgId, e.Sequence }).IsUnique();
        entity.HasIndex(e => new { e.OrgId, e.BookingId });
        entity.HasIndex(e => new { e.OrgId, e.CreatedAt });
    }
}
