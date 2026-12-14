using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Data.Configurations;

internal sealed class StayGuestConfiguration : IEntityTypeConfiguration<StayGuest>
{
    public void Configure(EntityTypeBuilder<StayGuest> entity)
    {
        entity.HasOne(s => s.Booking)
            .WithMany(b => b.StayGuests)
            .HasForeignKey(s => s.BookingId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasOne(s => s.Guest)
            .WithMany()
            .HasForeignKey(s => s.GuestId)
            .OnDelete(DeleteBehavior.SetNull);
        entity.HasOne<Org>().WithMany().HasForeignKey(s => s.OrgId)
            .OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(s => s.OrgId);
        entity.HasIndex(s => s.GuestId);

        entity.Property(s => s.ResidenceComuneCode).HasMaxLength(9);
        entity.Property(s => s.ResidenceComuneName).HasMaxLength(100);
        entity.Property(s => s.ResidenceProvince).HasMaxLength(2);
        entity.Property(s => s.ResidenceCountryCode).HasMaxLength(9);
        entity.Property(s => s.ResidenceCountryName).HasMaxLength(100);
        entity.Property(s => s.TourismType).HasMaxLength(IstatGuestFieldLists.MaxCodeLength);
        entity.Property(s => s.TravelWay).HasMaxLength(IstatGuestFieldLists.MaxCodeLength);
        entity.Property(s => s.EducationLevel).HasMaxLength(IstatGuestFieldLists.MaxCodeLength);
    }
}

/// <summary>
/// The guests of a stay as sent to Octorate (E03/F01/US01/T03): one row per booking and position (unique), going with the booking (cascade) and
/// carrying its org (restrict like every other <c>OrgId</c> foreign key). The retry job reads the rows to send again by status.
/// </summary>
internal sealed class StayGuestOctorateLinkConfiguration : IEntityTypeConfiguration<StayGuestOctorateLink>
{
    public void Configure(EntityTypeBuilder<StayGuestOctorateLink> entity)
    {
        entity.HasOne<Booking>()
            .WithMany()
            .HasForeignKey(l => l.BookingId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(l => new { l.BookingId, l.Position })
            .IsUnique()
            .HasDatabaseName(StayGuestOctorateLink.PositionIndexName);
        entity.HasOne<Org>().WithMany().HasForeignKey(l => l.OrgId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(l => new { l.OrgId, l.Status });
        entity.Property(l => l.PayloadHash).IsFixedLength();
    }
}
