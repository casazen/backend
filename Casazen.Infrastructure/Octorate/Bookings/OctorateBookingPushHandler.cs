using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Octorate.Bookings;

/// <summary>Apply connector and no-echo rules before any outbound booking operation, including manual retries.</summary>
public abstract class OctorateBookingPushHandler(
    DomainEventType trigger, IFeatureFlags featureFlags, ILogger logger) : IEventHandler<DomainEvent>
{
    private static readonly JsonSerializerOptions PayloadOptions = new() { PropertyNameCaseInsensitive = true };
    protected ILogger Logger { get; } = logger;

    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if ((domainEvent.Type != trigger && domainEvent.Type != DomainEventType.OctorateSyncRequested)
            || domainEvent.EntityId == Guid.Empty || !featureFlags.IsEnabled(FeatureFlags.OctorateConnector))
            return;

        BookingEventPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<BookingEventPayload>(domainEvent.PayloadJson, PayloadOptions);
        }
        catch (JsonException)
        {
            payload = null;
        }

        if (payload is null)
        {
            Logger.LogWarning(
                "Event {EventId} ({EventType}) of org {OrgId} has a payload that is not a booking event: nothing is sent to Octorate",
                domainEvent.Id, domainEvent.Type, domainEvent.OrgId);
            return;
        }

        if (payload.Origin == BookingEventOrigin.Octorate || FiscalCopy.IsOtaBookingSource(payload.Source))
            return;

        await PushBookingAsync(domainEvent, payload, ct);
    }

    protected abstract Task PushBookingAsync(DomainEvent domainEvent, BookingEventPayload payload, CancellationToken ct);
}
