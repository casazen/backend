using Casazen.Core.Entities;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class ComuneConfiguration : IEntityTypeConfiguration<Comune>
{
    public void Configure(EntityTypeBuilder<Comune> entity)
    {
        entity.HasIndex(c => c.CadastralCode)
            .IsUnique()
            .HasFilter("\"IsActive\"")
            .HasDatabaseName("IX_Comuni_CadastralCode_Active");
        entity.HasIndex(c => c.CadastralCode);
        entity.HasIndex(c => c.NormalizedName);
        entity.HasIndex(c => c.ProvinceCode);
        entity.HasIndex(c => c.RegionIstatCode);
        entity.HasOne(c => c.SourceImport)
            .WithMany()
            .HasForeignKey(c => c.SourceImportId)
            .OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(c => c.SourceImportId);
    }
}

internal sealed class ComuneImportConfiguration : IEntityTypeConfiguration<ComuneImport>
{
    public void Configure(EntityTypeBuilder<ComuneImport> entity)
    {
        entity.HasIndex(i => i.ImportedAt);
        entity.HasIndex(i => i.ReferenceDate);
    }
}
