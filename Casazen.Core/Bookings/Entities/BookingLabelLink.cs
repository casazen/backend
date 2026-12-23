using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Bookings.Entities;

[Table("BookingLabelLinks")]
public class BookingLabelLink : ITenantOwned
{
    public Guid BookingId { get; set; }
    public virtual Booking Booking { get; set; } = null!;

    public Guid LabelId { get; set; }
    public virtual BookingLabel Label { get; set; } = null!;

    public Guid OrgId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
