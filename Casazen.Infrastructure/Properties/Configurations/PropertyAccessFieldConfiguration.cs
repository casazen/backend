using Casazen.Core.Entities;
using Casazen.Core.Properties.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Properties.Configurations;

public sealed class PropertyAccessFieldConfiguration : IEntityTypeConfiguration<PropertyAccessField>
{
    public void Configure(EntityTypeBuilder<PropertyAccessField> builder)
    {
        builder.ToTable("PropertyAccessFields");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Key).HasMaxLength(PropertyAccessField.KeyMaxLength).IsRequired();
        builder.Property(f => f.Label).HasMaxLength(PropertyAccessField.LabelMaxLength).IsRequired();
        builder.Property(f => f.Type).HasConversion<string>().HasMaxLength(16);
        builder.Property(f => f.Visibility).HasConversion<string>().HasMaxLength(16);
        builder.Property(f => f.Value).HasMaxLength(PropertyAccessField.ValueMaxLength);
        builder.Property(f => f.SecretSetByUserId).HasMaxLength(128);
        builder.Property(f => f.TranslationsJson).HasColumnType("jsonb").IsRequired();
        builder.HasIndex(f => new { f.PropertyId, f.Key }).IsUnique().HasDatabaseName(PropertyAccessField.OncePerPropertyIndexName);
        builder.HasIndex(f => f.OrgId);
        builder.HasOne<Org>().WithMany().HasForeignKey(f => f.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Property>().WithMany().HasForeignKey(f => f.PropertyId).OnDelete(DeleteBehavior.Cascade);
    }
}
