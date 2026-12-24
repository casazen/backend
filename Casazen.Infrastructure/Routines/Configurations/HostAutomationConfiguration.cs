using Casazen.Core.Entities;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Routines.Configurations;

public sealed class HostAutomationConfiguration : IEntityTypeConfiguration<HostAutomation>
{
    public void Configure(EntityTypeBuilder<HostAutomation> builder)
    {
        builder.ToTable("HostAutomations");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.UpdatedByUserId).HasMaxLength(HostAutomation.UserIdMaxLength);
        builder.HasIndex(a => new { a.OrgId, a.Kind }).IsUnique().HasDatabaseName(HostAutomation.OrgKindIndexName);
        builder.HasIndex(a => a.OrgId).HasFilter("\"Enabled\"").HasDatabaseName("IX_HostAutomations_Enabled");
        builder.HasOne<Org>().WithMany().HasForeignKey(a => a.OrgId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class HostAutomationRunConfiguration : IEntityTypeConfiguration<HostAutomationRun>
{
    public void Configure(EntityTypeBuilder<HostAutomationRun> builder)
    {
        builder.ToTable("HostAutomationRuns");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Key).HasMaxLength(HostAutomationRun.KeyMaxLength).IsRequired();
        builder.Property(r => r.Code).HasMaxLength(HostAutomationRun.CodeMaxLength).IsRequired();
        builder.Property(r => r.Reasons).HasMaxLength(HostAutomationRun.ReasonsMaxLength).IsRequired();
        builder.Property(r => r.Text).HasMaxLength(HostAutomationRun.TextMaxLength);
        builder.Property(r => r.RequestedByUserId).HasMaxLength(HostAutomationRun.UserIdMaxLength);
        builder.Property(r => r.Attempts).IsConcurrencyToken();
        builder.HasIndex(r => new { r.OrgId, r.Kind, r.Key }).IsUnique().HasDatabaseName(HostAutomationRun.KeyIndexName);
        builder.HasIndex(r => new { r.OrgId, r.CompletedAt });
        builder.HasOne<Org>().WithMany().HasForeignKey(r => r.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Property>().WithMany().HasForeignKey(r => r.PropertyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Booking>().WithMany().HasForeignKey(r => r.BookingId).OnDelete(DeleteBehavior.Cascade);
    }
}
