using Casazen.Core.Multitenancy;

namespace Casazen.Core.CheckIn.Entities;

// The claim of one alert of the check-in queue: a booking is alerted at most once for each event, whatever the runs of the job.
public class CheckinQueueAlert : ITenantOwned
{
    public const int EventMaxLength = 64;

    public const string OncePerBookingAndEventIndexName = "UIX_CheckinQueueAlerts_BookingId_Event";

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid BookingId { get; set; }

    public string Event { get; set; } = string.Empty;

    public DateTime RaisedAt { get; set; }
}
