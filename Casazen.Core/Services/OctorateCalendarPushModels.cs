using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

public sealed record CalendarWindow(Guid PropertyId, DateOnly From, DateOnly To)
{
    public int Days => To.DayNumber - From.DayNumber + 1;
}

/// <summary>
/// What CasaZen writes for the nights of an interval of the calendar of a room (<c>values</c> of <c>POST /rest/v1/calendar/bulk</c>, E08/F05/US02/T01,
/// NF-36). A member left <c>null</c> is not sent: Octorate keeps what it holds for it.
/// </summary>
/// <param name="Availability">The units available (<c>availability</c>); only when the nights are closed with it (<c>Octorate:Calendar:CloseNightsWith</c>).</param>
/// <param name="Price">The price of a night, two decimals, in the currency of the accommodation.</param>
/// <param name="MinStay">The fewest nights of a stay that starts on the night (<c>minstay</c>).</param>
/// <param name="MaxStay">The most nights of a stay that starts on the night (<c>maxstay</c>).</param>
/// <param name="StopSells">The night is stopped for sale (<c>stopSells</c>).</param>
/// <param name="CloseToArrival">No arrival on the night (<c>closeToArrival</c>).</param>
/// <param name="CloseToDeparture">No departure on the day (<c>closeToDeparture</c>).</param>
/// <param name="CutOffDays">The fewest days ahead a stay may be booked (<c>cutOffDays</c>): the minimum advance of the rule, 0 when none.</param>
public sealed record OctorateCalendarValues(
    int? Availability = null,
    decimal? Price = null,
    int? MinStay = null,
    int? MaxStay = null,
    bool? StopSells = null,
    bool? CloseToArrival = null,
    bool? CloseToDeparture = null,
    int? CutOffDays = null)
{
    public bool IsEmpty =>
        Availability is null
        && Price is null
        && MinStay is null
        && MaxStay is null
        && StopSells is null
        && CloseToArrival is null
        && CloseToDeparture is null
        && CutOffDays is null;
}

/// <summary>One element of the array of the bulk call: one room, one interval of nights (both days included) and the values written to every night of it.</summary>
/// <param name="RoomId">The room (unit) of Octorate, <see cref="OctorateBookingTarget.ProductId"/>.</param>
/// <param name="From">First night, included.</param>
/// <param name="To">Last night, included.</param>
/// <param name="Values">What is written to each night.</param>
public sealed record OctorateCalendarUpdate(string RoomId, DateOnly From, DateOnly To, OctorateCalendarValues Values)
{
    public int Days => To.DayNumber - From.DayNumber + 1;
}

/// <summary>
/// What the channel manager answered to a bulk call it did not refuse: the ids of the processes it runs for the call (<c>process</c>). <b>None means
/// nothing was written</b>: the sandbox of 2 November answers 200 <c>success: true</c> with an empty <c>process</c> and a warning when the room has no license
/// (E08/F05/US02/T01), and that answer is never an acceptance.
/// </summary>
/// <param name="ProcessIds">The ids of the processes, in the order Octorate gave them; empty when it wrote nothing.</param>
public sealed record OctorateCalendarUpdateResult(IReadOnlyList<string> ProcessIds);

public sealed record CalendarChangeRecord(CalendarChangeProcess Process, IReadOnlyList<CalendarChangeChunk> Chunks)
{
    public Guid ProcessId => Process.Id;

    public bool NeedsRun => Process.State == CalendarChangeState.Queued;
}
