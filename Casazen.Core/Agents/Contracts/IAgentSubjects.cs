using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The cases a flow can work on, read in the organization of the caller.</summary>
public interface IAgentSubjects
{
    Task<AgentSubjectState?> ReadAsync(Guid orgId, string type, Guid id, CancellationToken ct);

    /// <summary>When the run has to be over: <paramref name="anchor"/> is one of <c>AgentDeadlineAnchors</c>. <c>null</c> when the case has no such moment.</summary>
    Task<DateTime?> MomentAsync(Guid orgId, AgentSubject subject, string anchor, CancellationToken ct);

    /// <summary>The last cases of a kind, for a trial.</summary>
    Task<IReadOnlyList<AgentSubject>> RecentAsync(Guid orgId, string type, IReadOnlyCollection<Guid>? propertyIds, int count, CancellationToken ct);

    /// <summary>
    /// The last jobs of suppliers that are still as one of these events leaves them, for a trial: a job that went on since is no longer the case the flow would meet. One job for
    /// each stay, the last.
    /// </summary>
    /// <param name="events">Names of events, as the starts of a flow write them.</param>
    Task<IReadOnlyList<AgentSubject>> RecentJobsAsync(Guid orgId, IReadOnlyCollection<string> events, IReadOnlyCollection<Guid>? propertyIds, int count, CancellationToken ct);

    /// <summary>
    /// The last cleanings CasaZen found late, for a trial, each with the moment it did: also the ones that were done, paid or called off since. One for each stay, the last, and
    /// never one whose hour was moved after that moment: it can no longer be seen late.
    /// </summary>
    /// <param name="bookingIds">Only the ones of these stays.</param>
    Task<IReadOnlyList<AgentSubject>> LateJobsAsync(Guid orgId, IReadOnlyCollection<Guid>? propertyIds, IReadOnlyCollection<Guid>? bookingIds, int count, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, AgentSubjectLabel>> LabelsAsync(Guid orgId, IReadOnlyCollection<AgentSubject> subjects, CancellationToken ct);

    /// <summary>Who the case is about, so that their names never leave the server in a prompt, however they are written.</summary>
    Task<IReadOnlyList<AgentPromptPerson>> PeopleAsync(Guid orgId, AgentSubject subject, CancellationToken ct);
}

/// <summary><paramref name="IsOver"/>: the case no longer exists as such, for example a cancelled booking.</summary>
public sealed record AgentSubjectState(AgentSubject Subject, bool IsOver);

public sealed record AgentSubjectLabel(string? Name, DateOnly? Date);

public static class AgentSubjectTypes
{
    public const string Booking = "booking";

    public const string Property = "property";

    public const string ServiceRequest = "serviceRequest";

    public const string Organization = "organization";

    public static IReadOnlyList<string> All { get; } = [Booking, Property, ServiceRequest, Organization];
}
