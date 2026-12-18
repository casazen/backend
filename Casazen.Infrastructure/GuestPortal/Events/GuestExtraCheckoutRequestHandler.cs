using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal.Events;

// The extras asked for at checkout wait for the booking: the host is asked to decide only once the stay is confirmed,
// never about a hold that may not be paid. Requests made later in the portal are announced when they are made.
public sealed class GuestExtraCheckoutRequestHandler(AppDbContext db, IFeatureFlags flags, GuestExtraHostAlerts alerts)
    : IEventHandler<DomainEvent>
{
    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (domainEvent.Type != DomainEventType.BookingConfirmed || domainEvent.EntityId == Guid.Empty || !flags.IsEnabled(FeatureFlags.GuestExtraRequestInbox))
            return;

        var orgId = domainEvent.OrgId;
        var bookingId = domainEvent.EntityId;
        var confirmed = await db.Bookings.AsNoTracking().AnyAsync(b => b.Id == bookingId && b.OrgId == orgId &&
            (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn), ct);
        if (!confirmed)
            return;

        var requests = await db.GuestHostExtraOrders.AsNoTracking()
            .Where(x => x.OrgId == orgId && x.BookingId == bookingId && x.NeedsApproval &&
                x.Status == GuestHostExtraStatus.Requested && x.StripeIntentId == null && x.CreatedAt <= domainEvent.OccurredAt)
            .Select(x => x.Id).ToListAsync(ct);
        // The alert is delivered once per request and person, so a redelivered event tells the host once.
        foreach (var orderId in requests)
            alerts.Raise(orgId, orderId, GuestExtraHostNotice.Requested);
    }
}
