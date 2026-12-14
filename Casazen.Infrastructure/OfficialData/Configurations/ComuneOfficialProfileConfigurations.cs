using Casazen.Core.Entities;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class ComuneOfficialProfileConfiguration : IEntityTypeConfiguration<ComuneOfficialProfile>
{
    public void Configure(EntityTypeBuilder<ComuneOfficialProfile> entity)
    {
        entity.Property(p => p.IstatCode).HasMaxLength(6).IsRequired();
        entity.HasMany(p => p.Versions)
            .WithOne()
            .HasForeignKey(v => v.IstatCode)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ComuneOfficialProfileVersionConfiguration(bool isNpgsql) : IEntityTypeConfiguration<ComuneOfficialProfileVersion>
{
    public void Configure(EntityTypeBuilder<ComuneOfficialProfileVersion> entity)
    {
        entity.Property(v => v.IstatCode).HasMaxLength(6).IsRequired();
        if (isNpgsql)
            entity.Property(v => v.ExtractJson).HasColumnType("jsonb");
        entity.HasIndex(v => new { v.IstatCode, v.VersionNumber }).IsUnique();
        if (isNpgsql)
        {
            entity.HasIndex(v => v.IstatCode)
                .IsUnique()
                .HasFilter("\"IsCurrent\"")
                .HasDatabaseName("IX_ComuneOfficialProfileVersions_IstatCode_Current");
        }
        else
        {
            entity.HasIndex(v => v.IstatCode);
        }
    }
}
