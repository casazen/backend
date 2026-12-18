using Casazen.Core.Properties.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Properties.Configurations;

public sealed class PropertyGroupConfiguration : IEntityTypeConfiguration<PropertyGroup>
{
    public void Configure(EntityTypeBuilder<PropertyGroup> builder)
    {
        builder.HasOne(g => g.Org).WithMany().HasForeignKey(g => g.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(g => new { g.OrgId, g.Name }).IsUnique().HasDatabaseName(PropertyGroup.NameIndexName);
    }
}
