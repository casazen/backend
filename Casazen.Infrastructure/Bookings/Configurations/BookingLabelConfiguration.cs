using Casazen.Core.Bookings.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Casazen.Infrastructure.Bookings.Configurations;

public sealed class BookingLabelConfiguration : IEntityTypeConfiguration<BookingLabel>
{
    public void Configure(EntityTypeBuilder<BookingLabel> builder)
    {
        builder.HasOne(l => l.Org).WithMany().HasForeignKey(l => l.OrgId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(l => new { l.OrgId, l.Name }).IsUnique().HasDatabaseName(BookingLabel.NameIndexName);
    }
}
