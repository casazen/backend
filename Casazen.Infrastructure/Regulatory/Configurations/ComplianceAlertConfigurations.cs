using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class ComplianceAlertStateConfiguration : IEntityTypeConfiguration<ComplianceAlertState>
{
    public void Configure(EntityTypeBuilder<ComplianceAlertState> entity)
    {
        entity.HasOne(s => s.Property)
            .WithMany()
            .HasForeignKey(s => s.PropertyId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Org>().WithMany().HasForeignKey(s => s.OrgId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(s => s.OrgId);
    }
}

/// <summary>
/// The monthly compliance summaries already sent (E03/F02/US01/T01, NF-52): one row per org and month. The unique index is what makes the
/// monthly email idempotent (a second run, a retry or a concurrent run loses on it and sends nothing more). The org restricts like every
/// other <c>OrgId</c> foreign key (TN-2).
/// </summary>
internal sealed class ComplianceMonthlySummaryLogConfiguration : IEntityTypeConfiguration<ComplianceMonthlySummaryLog>
{
    public void Configure(EntityTypeBuilder<ComplianceMonthlySummaryLog> entity)
    {
        entity.HasOne<Org>().WithMany().HasForeignKey(l => l.OrgId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(l => new { l.OrgId, l.YearMonth })
            .IsUnique()
            .HasDatabaseName(ComplianceMonthlySummaryLog.OrgMonthIndexName);
    }
}

internal sealed class ComplianceSendLogEntryConfiguration : IEntityTypeConfiguration<ComplianceSendLogEntry>
{
    public void Configure(EntityTypeBuilder<ComplianceSendLogEntry> entity)
    {
        entity.HasOne(e => e.Property)
            .WithMany()
            .HasForeignKey(e => e.PropertyId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Booking>()
            .WithMany()
            .HasForeignKey(e => e.BookingId)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasOne<Org>().WithMany().HasForeignKey(e => e.OrgId).OnDelete(DeleteBehavior.Restrict);
    }
}
