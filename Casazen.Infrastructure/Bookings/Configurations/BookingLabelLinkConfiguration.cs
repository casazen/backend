using Casazen.Core.Bookings.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Bookings.Configurations;

public sealed class BookingLabelLinkConfiguration : IEntityTypeConfiguration<BookingLabelLink>
{
    public void Configure(EntityTypeBuilder<BookingLabelLink> builder)
    {
        builder.HasKey(l => new { l.BookingId, l.LabelId });
        builder.HasOne(l => l.Booking).WithMany().HasForeignKey(l => l.BookingId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(l => l.Label).WithMany().HasForeignKey(l => l.LabelId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(l => l.LabelId);
    }
}
