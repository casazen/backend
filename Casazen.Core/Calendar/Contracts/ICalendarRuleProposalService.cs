using Casazen.Core.Authorization;
using Casazen.Core.Pricing.Enums;

namespace Casazen.Core.Calendar.Contracts;

public enum CalendarRuleMode
{
    MinNights,

    /// <summary>Back to the minimum stay of the house, without the one written on the calendar.</summary>
    HouseMinNights,

    /// <summary>The free nights nobody can book, because every stay there is shorter than its minimum, get a minimum as long as they are.</summary>
    FillGaps,

    CloseArrivals,

    OpenArrivals,

    CloseDepartures,

    OpenDepartures,
}

public sealed record CalendarRuleRequest(IReadOnlyList<Guid> PropertyIds, DateOnly From, DateOnly To, CalendarRuleMode Mode)
{
    public IReadOnlySet<DayOfWeek>? DaysOfWeek { get; init; }

    public int? MinNights { get; init; }
}

/// <param name="MinNights">The minimum stay in force: the one of the night, else the one of the house, else one night.</param>
public readonly record struct CalendarRuleState(int MinNights, bool ArrivalsClosed, bool DeparturesClosed);

public sealed record CalendarRuleNight(DateOnly Date, CalendarRuleState Before, CalendarRuleState After, bool Taken)
{
    public bool Changes => Before != After;

    /// <summary>The night is in a gap that is being filled: it may already have the minimum stay the gap gets, and then it does not change.</summary>
    public bool InFilledGap { get; init; }

    public RevenueHold Hold { get; init; }
}

public sealed record CalendarRuleHouse(Guid PropertyId, string Name, IReadOnlyList<CalendarRuleNight> Nights, CalendarChannelReach Reach);

public sealed record CalendarRuleProposal(IReadOnlyList<CalendarRuleHouse> Houses, CalendarProposalMark Mark)
{
    public int ChangedNights => Houses.Sum(house => house.Nights.Count(night => night.Changes));

    public bool IsHeld => Houses.Any(house => house.Nights.Any(night => night.Hold != RevenueHold.None));
}

public sealed record CalendarRuleApplyResult(CalendarProposalOutcome Outcome, CalendarRuleProposal Proposal);

/// <summary>
/// A change of the minimum stay or of the arrivals and departures of some nights, seen before it is made. The rules are computed here, never by who asks, and they are read again
/// before writing.
/// </summary>
public interface ICalendarRuleProposalService
{
    Task<CalendarRuleProposal> ProposeAsync(HostScope scope, CalendarRuleRequest request, CancellationToken ct);

    /// <summary>Writes the proposal only if it is still the one that was seen. All the nights or none.</summary>
    Task<CalendarRuleApplyResult> ApplyAsync(HostScope scope, CalendarRuleRequest request, string mark, string userId, CancellationToken ct);
}
