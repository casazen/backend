using Casazen.Core.Owners.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Owners.Configurations;

public sealed class OrgOwnerPortalSettingsConfiguration : IEntityTypeConfiguration<OrgOwnerPortalSettings>
{
    public void Configure(EntityTypeBuilder<OrgOwnerPortalSettings> builder)
    {
        builder.Property(s => s.OrgId).ValueGeneratedNever();
        builder.HasOne(s => s.Org).WithOne().HasForeignKey<OrgOwnerPortalSettings>(s => s.OrgId).OnDelete(DeleteBehavior.Cascade);
    }
}
