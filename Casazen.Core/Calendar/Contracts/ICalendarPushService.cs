namespace Casazen.Core.Services;

/// <summary>
/// Sends the chunks of a calendar change to the channel manager and records what it answered (E08/F05/US02/T01, NF-36, NF-78): the work of the job that
/// runs a process, once right after the change is committed and again, if something is left, when the process is due.
/// </summary>
/// <remarks>
/// <para><b>Only a connected property, only while the connector is on.</b> Nothing leaves while <c>Features:OctorateConnector</c> is off (the chunks wait),
/// and a chunk whose property is not mirrored any more (the connection was lost, the mapping is to decide again) is <c>Skipped</c>, never sent.</para>
/// <para><b>What an answer means.</b> A process id is <c>Accepted</c>; success <b>without</b> a process id writes nothing and is <c>Failed</c> with
/// <c>octorate_room_not_licensed</c>, never accepted. A rate limit, a 5xx or a timeout keeps the chunk <c>Pending</c> with the next attempt a back-off
/// later (1, 2, 4, 8 minutes) and fails it with <c>octorate_unavailable</c> after the fifth attempt; a refusal of the access is
/// <c>octorate_not_authorized</c>; another refusal <c>octorate_request_rejected</c>. A quota that is nearly used postpones the chunk with
/// <c>octorate_quota_low</c> on the process and the next attempt five minutes later, never a failure.</para>
/// <para><b>The state of the process</b> is derived from its chunks (<see cref="CalendarPushRules.Derive"/>) and never says «published»: sent is
/// «accepted by the channel manager».</para>
/// </remarks>
public interface ICalendarPushService
{
    /// <summary>
    /// Sends the <c>Pending</c> chunks of the process, one call for each (under the lock of the process: a second run that finds it taken leaves), and
    /// derives the state of the process from its chunks. Does nothing for a process that is not <c>Queued</c> or <c>Sending</c>, or that does not exist. A
    /// failure that is not the channel manager's (a bug, the database) is not swallowed: it goes up and the chunks keep what was saved.
    /// </summary>
    Task RunAsync(Guid processId, CancellationToken cancellationToken = default);
}

/// <summary>
/// What follows a calendar change after it was recorded: the processes that are due and the retry the host asks for.
/// </summary>
public interface ICalendarChangeRunner
{
    /// <summary>
    /// Sends the processes that are due (<c>Queued</c> or <c>Sending</c> with <c>NextAttemptAt</c> reached, <see cref="ICalendarPushService.RunAsync"/>): the oldest first,
    /// a bounded batch, one org at a time, so the quota of one org never starves another. A chunk the channel manager accepted is done: Octorate considers a write finished
    /// when it accepts the bulk call. Does nothing while the connector is off. Returns how many processes it ran.
    /// </summary>
    Task<int> RunDueAsync(CancellationToken cancellationToken = default);

    Task<Entities.Enums.CalendarChangeState> RetryAsync(Guid processId, CancellationToken cancellationToken = default);
}
