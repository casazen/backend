using Casazen.Core.Authorization;

namespace Casazen.Core.Pricing.Contracts;

public enum PriceProposalMode
{
    /// <summary>What the price configurator of the house says for each night.</summary>
    Suggested,

    /// <summary>The price of today, more or less a percentage.</summary>
    Percent,

    /// <summary>One price the person said.</summary>
    Set,

    /// <summary>Back to the price of the house, without the one written on the calendar.</summary>
    Clear,
}

public enum PriceReason
{
    HighSeason,
    LowSeason,
    Holiday,
    Asked,
    BackToHousePrice,

    /// <summary>Unchanged: a person wrote it on the calendar, and nobody asked to replace it.</summary>
    WrittenByHand,

    /// <summary>Unchanged: nothing to say about this night.</summary>
    Same,
}

/// <param name="To">The last night, included.</param>
public sealed record PriceProposalRequest(IReadOnlyList<Guid> PropertyIds, DateOnly From, DateOnly To, PriceProposalMode Mode)
{
    public IReadOnlySet<DayOfWeek>? DaysOfWeek { get; init; }

    /// <summary>The percentage or the price, according to the mode.</summary>
    public decimal? Value { get; init; }

    public decimal? NotBelow { get; init; }

    public decimal? NotAbove { get; init; }

    public bool ReplaceWrittenByHand { get; init; }
}

public enum PriceChannelWay
{
    /// <summary>The site and the direct booking of CasaZen read the price where it is.</summary>
    Direct,

    ChannelManager,

    /// <summary>An iCal calendar carries the taken nights and nothing else.</summary>
    CalendarOnly,
}

public sealed record PriceChannel(string Name, PriceChannelWay Way, bool Receives);

public sealed record PriceNight(DateOnly Date, decimal Before, decimal After, PriceReason Why, bool Taken)
{
    public bool Changes => Before != After;
}

public sealed record PriceProposalHouse(Guid PropertyId, string Name, string Currency, IReadOnlyList<PriceNight> Nights, IReadOnlyList<PriceChannel> Channels, bool RoomNotChosen);

public sealed record PriceProposal(IReadOnlyList<PriceProposalHouse> Houses, PriceProposalMark Mark)
{
    public int ChangedNights => Houses.Sum(house => house.Nights.Count(night => night.Changes));
}

/// <summary>What a yes is given to: the prices as they were and as they would be, night by night.</summary>
public sealed record PriceProposalMark(string Before, string After)
{
    public override string ToString() => $"{Before}-{After}";
}

public enum PriceApplyOutcome
{
    Applied,

    /// <summary>The same proposal was already carried out.</summary>
    AlreadyApplied,

    /// <summary>The prices moved after the proposal: nothing is written, and <c>Proposal</c> says how they are now.</summary>
    Changed,

    NothingToChange,
}

public sealed record PriceApplyResult(PriceApplyOutcome Outcome, PriceProposal Proposal);

/// <summary>
/// A change of the prices of some nights, seen before it is made. CasaZen has one price for a night: it is the same for every channel, and the proposal says which channels receive it.
/// </summary>
public interface IPriceProposalService
{
    Task<PriceProposal> ProposeAsync(HostScope scope, PriceProposalRequest request, CancellationToken ct);

    /// <summary>Writes the proposal only if it is still the one that was seen. All the nights or none.</summary>
    Task<PriceApplyResult> ApplyAsync(HostScope scope, PriceProposalRequest request, string mark, string userId, CancellationToken ct);
}

public static class PriceProposalErrors
{
    public const string ModuleMissing = "pricing.module_missing";

    public const string ConfiguratorOff = "pricing.configurator_off";

    public const string BasePriceMissing = "pricing.base_price_missing";
}
