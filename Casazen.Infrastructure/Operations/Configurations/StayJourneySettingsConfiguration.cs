using Casazen.Core.Operations.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Operations.Configurations;

public sealed class StayJourneySettingsConfiguration : IEntityTypeConfiguration<StayJourneySettings>
{
    public void Configure(EntityTypeBuilder<StayJourneySettings> builder)
    {
        builder.ToTable("StayJourneySettings");
        builder.HasKey(s => s.Id);
        builder.HasIndex(s => s.OrgId).IsUnique();
        builder.Property(s => s.DisabledSteps).HasMaxLength(StayJourneySettings.DisabledStepsMaxLength).IsRequired();
        builder.Property(s => s.UpdatedByUserId).HasMaxLength(255);
        builder.HasOne<Casazen.Core.Entities.Org>().WithMany().HasForeignKey(s => s.OrgId).OnDelete(DeleteBehavior.Cascade);
    }
}
