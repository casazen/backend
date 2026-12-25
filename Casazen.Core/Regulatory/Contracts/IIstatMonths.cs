using Casazen.Core.Authorization;

namespace Casazen.Core.Regulatory.Contracts;

/// <summary>
/// The ISTAT report of a closed month, house by house: straight to the region where CasaZen may, else on the site of the region the client connected, else with the numbers ready for a
/// person. A month leaves once, whatever the way, and it is done only when something proves it.
/// </summary>
public interface IIstatMonths
{
    /// <summary>The last month that is over: the one a report is about.</summary>
    DateOnly LastMonth { get; }

    /// <summary>
    /// What to do for each house with a report to make. It sends nothing and opens no site. A month before the last one is only for a person, and only for the houses that are asked by name.
    /// </summary>
    Task<IReadOnlyList<IstatMonthPlan>> PlanAsync(Guid orgId, DateOnly month, IReadOnlyCollection<Guid>? propertyIds, CancellationToken ct);

    /// <summary>Sends the month by the way of its plan, which a person said yes to: if the stays changed since then it sends nothing.</summary>
    Task<IstatMonthOutcome> SendAsync(IstatMonthWork work, CancellationToken ct);

    /// <summary>Looks on the site for the receipt of a month and compares it with the stays, whoever sent it.</summary>
    Task<IstatMonthOutcome> FetchReceiptAsync(IstatMonthWork work, CancellationToken ct);

    /// <summary>Leaves the months to a person: one open activity for each, with why, the numbers and what to do.</summary>
    Task<int> HandOverAsync(Guid orgId, string userId, IReadOnlyList<IstatMonthLeft> left, CancellationToken ct);

    /// <summary>Whether every month is proven or somebody has it in hand.</summary>
    Task<IstatMonthStanding> StandingAsync(Guid orgId, DateOnly month, IReadOnlyCollection<Guid>? propertyIds, CancellationToken ct);
}

/// <param name="UnderWay">Leaving right now: nobody can say yet how it went.</param>
/// <param name="Unfollowed">Still to send or to check, without a person on it.</param>
public sealed record IstatMonthStanding(int Proven, int Open, int UnderWay, int Unfollowed);

public enum IstatRoute
{
    /// <summary>Nothing to do: it is proven, somebody else sends it, or it is leaving now.</summary>
    None = 0,

    Direct = 1,

    Site = 2,

    Person = 3,
}

/// <param name="Nights">The presences: one for each guest and night.</param>
public sealed record IstatMonthTotals(int Arrivals, int Departures, int Nights);

/// <param name="Code">One of <see cref="IstatMonthCodes"/>.</param>
/// <param name="Seal">Changes when anything that would be sent changes: a yes is worth for this content only.</param>
public sealed record IstatMonthPlan(Guid PropertyId, string House, DateOnly Month, IstatRoute Route, string Code, IstatMonthTotals Totals, string Seal)
{
    /// <summary>Stays without the actual arrival, departure or all their guests: until then no number is certain.</summary>
    public int StaysToComplete { get; init; }

    /// <summary>One of <see cref="IstatBlockCodes"/>.</summary>
    public string? DirectBlock { get; init; }

    public string? SiteBlock { get; init; }

    public IstatSiteCheck? Site { get; init; }

    /// <summary>Days whose rooms and beds nobody confirmed: the ones of the house are used.</summary>
    public int DaysWithUsualRooms { get; init; }

    public DateTime? DueAt { get; init; }

    public string? Region { get; init; }

    /// <summary>The official address where a person makes the report, when it is known.</summary>
    public string? RegionSite { get; init; }

    /// <summary>What was already sent and does not add up.</summary>
    public ReviewProblem? Problem { get; init; }

    /// <summary>A person sent it, or the answer never came: the site may already have its receipt.</summary>
    public bool CanReadReceipt { get; init; }
}

public sealed record IstatMonthWork(Guid OrgId, string UserId, Guid? RunId, IstatMonthPlan Plan);

/// <param name="Code">One of <see cref="IstatMonthCodes"/>.</param>
public sealed record IstatMonthOutcome(Guid PropertyId, string Code)
{
    /// <summary>Why the site stopped, in its own code.</summary>
    public string? SiteReason { get; init; }

    public Guid? ConnectionId { get; init; }

    /// <summary>Where the file the site gave is kept.</summary>
    public string? Receipt { get; init; }

    public IReadOnlyDictionary<string, string> Facts { get; init; } = new Dictionary<string, string>();
}

/// <param name="Code">Why it is left: the code of its plan, or how the attempt ended.</param>
/// <param name="SiteReason">The words of why the site stopped.</param>
public sealed record IstatMonthLeft(IstatMonthPlan Plan, string Code, string? SiteReason);

/// <summary>The numbers of a month in a file, for who sends it by hand or wants to check it.</summary>
public interface IIstatMonthReport
{
    Task<IstatReportFile> BuildAsync(HostScope scope, DateOnly month, bool asSheet, string? language, CancellationToken ct);
}

public sealed record IstatReportFile(byte[] Content, string ContentType, string FileName);
