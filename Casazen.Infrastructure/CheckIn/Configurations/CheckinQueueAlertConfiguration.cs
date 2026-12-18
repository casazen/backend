using Casazen.Core.CheckIn.Entities;
using Casazen.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.CheckIn.Configurations;

public sealed class CheckinQueueAlertConfiguration : IEntityTypeConfiguration<CheckinQueueAlert>
{
    public void Configure(EntityTypeBuilder<CheckinQueueAlert> builder)
    {
        builder.ToTable("CheckinQueueAlerts");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Event).HasMaxLength(CheckinQueueAlert.EventMaxLength).IsRequired();
        builder.HasIndex(a => new { a.BookingId, a.Event }).IsUnique().HasDatabaseName(CheckinQueueAlert.OncePerBookingAndEventIndexName);
        builder.HasIndex(a => a.OrgId);
        builder.HasOne<Org>().WithMany().HasForeignKey(a => a.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Booking>().WithMany().HasForeignKey(a => a.BookingId).OnDelete(DeleteBehavior.Cascade);
    }
}
