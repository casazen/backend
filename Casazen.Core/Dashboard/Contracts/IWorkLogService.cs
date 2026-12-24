using Casazen.Core.Authorization;

namespace Casazen.Core.Dashboard.Contracts;

public enum WorkKind
{
    Cleaning = 1,
    Reply = 2,
    PoliceReport = 3,
    Balance = 4,
    GuestDocuments = 5,
    OwnerDocument = 6,
    BookingRequest = 7,
    Identity = 8,
    Other = 9,
}

public enum WorkActor
{
    Person = 1,
    CasaZen = 2,
}

/// <param name="Key">Names the work itself: the same work read twice, or known from two sources, is one entry.</param>
/// <param name="UserId">Who did it, when the source keeps the person.</param>
public sealed record WorkLogEntry(string Key, Guid OrgId, Guid? PropertyId, WorkKind Kind, WorkActor Actor, string? UserId, DateTime At);

public sealed record WorkKindCount(WorkKind Kind, int Count);

public sealed record WorkLogSummary(int PeopleToday, int CasaZenToday, IReadOnlyList<WorkKindCount> LastMonth);

/// <summary>The closed work of an organization, read from the records that already prove it: nothing is written, no guest data comes out.</summary>
public interface IWorkLogService
{
    Task<IReadOnlyList<WorkLogEntry>> ReadAsync(HostScope scope, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    Task<WorkLogSummary> SummaryAsync(HostScope scope, CancellationToken ct = default);
}
