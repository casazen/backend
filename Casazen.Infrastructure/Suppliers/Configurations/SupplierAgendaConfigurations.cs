using Casazen.Core.Entities;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class SupplierBusyWindowConfiguration : IEntityTypeConfiguration<SupplierBusyWindow>
{
    public void Configure(EntityTypeBuilder<SupplierBusyWindow> entity)
    {
        entity.HasOne(w => w.SupplierProfile)
            .WithMany()
            .HasForeignKey(w => w.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(w => new { w.OrgId, w.StartUtc })
            .HasDatabaseName("IX_SupplierBusyWindows_OrgId_StartUtc");

        // SP-05: the iCal sync writes one row per occurrence of a feed event and finds it again by this key at every sync
        // (the UID, and the start because a series repeats the UID), so the same occurrence is never stored twice. The
        // windows the supplier sets by hand have no ExternalUid and are outside the index.
        entity.HasIndex(w => new { w.OrgId, w.ExternalUid, w.StartUtc })
            .IsUnique()
            .HasFilter("\"ExternalUid\" IS NOT NULL")
            .HasDatabaseName("UIX_SupplierBusyWindows_OrgId_ExternalUid_StartUtc");

        entity.ToTable(t => t.HasCheckConstraint("CK_SupplierBusyWindows_Interval", "\"StartUtc\" < \"EndUtc\""));
    }
}

internal sealed class SupplierFreeCalendarEventConfiguration : IEntityTypeConfiguration<SupplierFreeCalendarEvent>
{
    public void Configure(EntityTypeBuilder<SupplierFreeCalendarEvent> entity)
    {
        entity.HasOne(e => e.SupplierProfile)
            .WithMany()
            .HasForeignKey(e => e.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(e => new { e.OrgId, e.DecisionKey })
            .IsUnique()
            .HasDatabaseName("UIX_SupplierFreeCalendarEvents_OrgId_DecisionKey");

        entity.HasIndex(e => new { e.OrgId, e.Decision, e.NextStartUtc })
            .HasDatabaseName("IX_SupplierFreeCalendarEvents_OrgId_Decision_NextStartUtc");
    }
}

internal sealed class SupplierTimeOffConfiguration : IEntityTypeConfiguration<SupplierTimeOff>
{
    public void Configure(EntityTypeBuilder<SupplierTimeOff> entity)
    {
        entity.HasOne(t => t.SupplierProfile)
            .WithMany()
            .HasForeignKey(t => t.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(t => new { t.OrgId, t.FromDate })
            .HasDatabaseName("IX_SupplierTimeOff_OrgId_FromDate");

        entity.ToTable(t => t.HasCheckConstraint("CK_SupplierTimeOff_Dates", "\"FromDate\" <= \"ToDate\""));
    }
}

internal sealed class SupplierWorkingHoursConfiguration : IEntityTypeConfiguration<SupplierWorkingHours>
{
    public void Configure(EntityTypeBuilder<SupplierWorkingHours> entity)
    {
        entity.HasOne(h => h.SupplierProfile)
            .WithMany()
            .HasForeignKey(h => h.OrgId)
            .OnDelete(DeleteBehavior.Cascade);

        entity.HasIndex(h => new { h.OrgId, h.Weekday, h.StartMinute })
            .IsUnique()
            .HasDatabaseName("UIX_SupplierWorkingHours_OrgId_Weekday_StartMinute");

        entity.ToTable(t =>
        {
            t.HasCheckConstraint(
                "CK_SupplierWorkingHours_Capacity",
                $"\"Capacity\" BETWEEN {SupplierAgendaLimits.MinParallelJobs} AND {SupplierAgendaLimits.MaxParallelJobs}");
            t.HasCheckConstraint("CK_SupplierWorkingHours_Weekday", "\"Weekday\" BETWEEN 0 AND 6");
            t.HasCheckConstraint(
                "CK_SupplierWorkingHours_Minutes",
                $"\"StartMinute\" >= 0 AND \"StartMinute\" < \"EndMinute\" AND \"EndMinute\" <= {SupplierAgendaLimits.MinutesPerDay}");
        });
    }
}
