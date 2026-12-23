using Casazen.Core.Entities;
using Casazen.Core.Properties.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Properties.Configurations;

public sealed class OrgPropertyDefaultsConfiguration : IEntityTypeConfiguration<OrgPropertyDefaults>
{
    public void Configure(EntityTypeBuilder<OrgPropertyDefaults> builder)
    {
        builder.Property(d => d.OrgId).ValueGeneratedNever();
        builder.HasOne(d => d.Org).WithOne().HasForeignKey<OrgPropertyDefaults>(d => d.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<CancellationPolicy>().WithMany().HasForeignKey(d => d.CancellationPolicyId).OnDelete(DeleteBehavior.SetNull);
    }
}
