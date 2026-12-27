using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record PropertiesListInput(bool? OnlyActive);

public sealed class PropertiesListTool(IPropertyService properties, AgentToolReach reach) : AgentTool<PropertiesListInput>
{
    public const string Name = "properties.list";

    private const int Most = 100;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": { "onlyActive": { "type": "boolean", "description": "True when missing." } },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The houses for short stays the automation may work on: identifier, name, town, guests, whether they are active.")
    {
        Gives = "{total, properties: [{propertyId, name, city, maxGuests, active}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(PropertiesListInput input, AgentToolCall call, CancellationToken ct)
    {
        var houses = await reach.OfAsync(call, ct);
        var found = (await properties.GetPropertiesAsync(houses.Host, RentalMode.Short))
            .Where(property => property.ArchivedAt is null && houses.Contains(property.Id) && (input.OnlyActive == false || (property.IsActive && !property.IsPaused)))
            .OrderBy(property => property.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(property => property.Id)
            .ToList();
        return Done(new
        {
            total = found.Count,
            properties = found.Take(Most).Select(property => new
            {
                propertyId = property.Id,
                name = property.Name,
                city = property.City,
                maxGuests = property.MaxGuests,
                active = property.IsActive && !property.IsPaused,
            }).ToList(),
        });
    }
}

public sealed record PropertyInput(Guid PropertyId);

public sealed class PropertiesGetTool(IPropertyService properties, IPropertyRoomService rooms) : AgentTool<PropertyInput>
{
    public override AgentToolDescriptor Descriptor { get; } = new(
        "properties.get", 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": { "propertyId": { "type": "string", "format": "uuid" } },
          "required": ["propertyId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "One house: rooms and beds, guests, hours of arrival and departure, nightly price and minimum stay as they are set today.")
    {
        Gives = "{propertyId, name, city, active, timeZone, maxGuests, bedrooms, bathrooms, beds?, rooms: [{type, beds}], enterFrom: HH:mm, leaveBy: HH:mm, nightlyPrice, cleaningFee, currency, minNights?}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(PropertyInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await properties.GetPropertyRecordAsync(input.PropertyId) is not { } property || property.OrgId != call.OrgId)
            return Refused("property_not_found");

        var known = await rooms.GetAsync(property.Id, ct) ?? [];
        return Done(new
        {
            propertyId = property.Id,
            name = property.Name,
            city = property.City,
            active = property.IsActive && !property.IsPaused,
            timeZone = property.Timezone,
            maxGuests = property.MaxGuests,
            bedrooms = property.Bedrooms,
            bathrooms = property.Bathrooms,
            beds = property.Beds,
            rooms = known.Select(room => new { type = room.Type, beds = room.Beds }).ToList(),
            enterFrom = Hour(property.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime),
            leaveBy = Hour(property.CheckOutBy ?? BookingFlowRules.FallbackCheckOutTime),
            nightlyPrice = property.NightlyRate,
            cleaningFee = property.CleaningFee,
            currency = property.Currency,
            minNights = property.MinNights,
        });
    }

    private static string Hour(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
}

public sealed record CalendarInput(DateOnly From, DateOnly To, IReadOnlyList<Guid>? PropertyIds);

public sealed class CalendarAvailabilityTool(IHostCalendarService calendar, AgentToolReach reach) : AgentTool<CalendarInput>
{
    public override AgentToolDescriptor Descriptor { get; } = new(
        "calendar.availability", 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": {
            "from": { "type": "string", "format": "date" },
            "to": { "type": "string", "format": "date", "description": "Up to 92 days after from." },
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "maxItems": 50 }
          },
          "required": ["from", "to"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The calendar of the houses in a period: what takes the nights (booking, external calendar, block) and the free periods. A free period is not a price nor a promise to a guest.")
    {
        Gives = "{from, to, propertiesTotal, properties: [{propertyId, name, minNights?, taken: [{kind, bookingId?, from, to}], free: [{from, to, nights}]}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(CalendarInput input, AgentToolCall call, CancellationToken ct)
    {
        if (input.To <= input.From)
            return Refused(AgentReasons.ToolInputInvalid);

        var houses = await reach.OfAsync(call, ct);
        var named = input.PropertyIds is { Count: > 0 } ids ? ids.Where(id => houses.Contains(id)).ToList() : null;
        // The nights of an archived house are there for who asks about it by name, and are free nights to sell for nobody.
        var view = await calendar.GetCalendarAsync(houses.Host, new HostCalendarQuery(input.From, input.To, named ?? houses.PropertyIds, WithoutArchived: named is null), ct);
        return Done(new
        {
            from = input.From,
            to = input.To,
            propertiesTotal = view.PropertiesTotal,
            properties = view.Properties.Select(property =>
            {
                var taken = view.Items.Where(item => item.PropertyId == property.Id && TakesNights(item)).OrderBy(item => item.From).ToList();
                return new
                {
                    propertyId = property.Id,
                    name = property.Name,
                    minNights = property.MinNights,
                    taken = taken.Select(item => new
                    {
                        kind = item.Type,
                        bookingId = item switch { BookingCalendarItem booking => booking.Id, IcalCalendarItem ical => ical.BookingId, _ => (Guid?)null },
                        from = item.From,
                        to = item.To,
                    }).ToList(),
                    free = FreePeriods(input.From, input.To, taken.Select(item => (item.From, item.To))).Select(period => new { from = period.From, to = period.To, nights = period.To.DayNumber - period.From.DayNumber }).ToList(),
                };
            }).ToList(),
        });
    }

    internal static bool TakesNights(CalendarItem item) => item is IcalCalendarItem or BlockCalendarItem or BookingCalendarItem { Status: not BookingStatus.Cancelled };

    /// <summary>From the day a guest may arrive to the day the next one does: the last day of a stay is free for an arrival.</summary>
    internal static IEnumerable<(DateOnly From, DateOnly To)> FreePeriods(DateOnly from, DateOnly to, IEnumerable<(DateOnly From, DateOnly To)> taken)
    {
        var at = from;
        foreach (var (start, end) in taken.OrderBy(period => period.From))
        {
            if (start > at)
                yield return (at, start < to ? start : to);
            if (end > at)
                at = end;
            if (at >= to)
                yield break;
        }

        if (at < to)
            yield return (at, to);
    }
}
