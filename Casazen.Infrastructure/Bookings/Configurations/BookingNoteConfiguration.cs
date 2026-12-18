using Casazen.Core.Bookings.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Bookings.Configurations;

public sealed class BookingNoteConfiguration : IEntityTypeConfiguration<BookingNote>
{
    public void Configure(EntityTypeBuilder<BookingNote> builder)
    {
        builder.Property(n => n.Audience).HasConversion<string>().HasMaxLength(16);
        builder.HasOne(n => n.Booking).WithMany().HasForeignKey(n => n.BookingId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(n => new { n.OrgId, n.BookingId, n.CreatedAt });
    }
}
