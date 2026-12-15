using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

public static class CalendarPushRules
{
    public const int MaxAttempts = 5;

    public static TimeSpan QuotaRetryAfter { get; } = TimeSpan.FromMinutes(5);

    public const char TruncatedMarker = '+';

    private const char IdSeparator = ',';

    public static TimeSpan BackoffAfter(int attempts) => attempts switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(4),
        _ => TimeSpan.FromMinutes(8),
    };

    /// <summary>
    /// The state of a process from the states of its chunks: <see cref="CalendarChangeState.Applied"/> when there is nothing to send, <c>Queued</c> or
    /// <c>Sending</c> while a chunk is still to send, then <c>Failed</c> (no chunk accepted), <c>PartiallySent</c> (some accepted, some failed),
    /// <c>Sent</c> (every chunk accepted: the final state of a write, since Octorate considers it done when it accepts the bulk call) or <c>Confirmed</c> (every chunk
    /// confirmed, which only older rows carry). It never says «published»: <c>Sent</c> is the channel manager accepting the work.
    /// </summary>
    public static CalendarChangeState Derive(IEnumerable<CalendarChunkState> chunkStates)
    {
        ArgumentNullException.ThrowIfNull(chunkStates);

        int pending = 0, accepted = 0, confirmed = 0, failed = 0, total = 0;
        foreach (var state in chunkStates)
        {
            total++;
            switch (state)
            {
                case CalendarChunkState.Pending:
                    pending++;
                    break;
                case CalendarChunkState.Accepted:
                    accepted++;
                    break;
                case CalendarChunkState.Confirmed:
                    confirmed++;
                    break;
                case CalendarChunkState.Failed:
                    failed++;
                    break;
            }
        }

        if (total == 0)
            return CalendarChangeState.Applied;

        if (pending > 0)
            return accepted + confirmed > 0 ? CalendarChangeState.Sending : CalendarChangeState.Queued;

        if (failed > 0)
            return accepted + confirmed > 0 ? CalendarChangeState.PartiallySent : CalendarChangeState.Failed;

        if (accepted + confirmed == 0)
            return CalendarChangeState.Applied;

        return accepted > 0 ? CalendarChangeState.Sent : CalendarChangeState.Confirmed;
    }

    public static bool IsSettled(IEnumerable<CalendarChunkState> chunkStates)
    {
        ArgumentNullException.ThrowIfNull(chunkStates);

        return !chunkStates.Any(state => state is CalendarChunkState.Pending);
    }

    /// <summary>
    /// The ids of the processes of the channel manager as kept in <see cref="CalendarChangeChunk.OctorateProcessId"/>: distinct, in order, separated by
    /// commas. A list that does not fit the column keeps the ids that fit and ends with <see cref="TruncatedMarker"/>, so a chunk whose ids are not all kept
    /// is never read as confirmed. <c>null</c> for no id.
    /// </summary>
    public static string? JoinProcessIds(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var distinct = ids
            .Select(id => id?.Trim() ?? string.Empty)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (distinct.Count == 0)
            return null;

        var limit = CalendarChangeChunk.OctorateProcessIdMaxLength;
        var all = string.Join(IdSeparator, distinct);
        if (all.Length <= limit)
            return all;

        var kept = new List<string>();
        var length = 1;
        foreach (var id in distinct)
        {
            var next = id.Length + (kept.Count > 0 ? 1 : 0);
            if (length + next > limit)
                break;

            kept.Add(id);
            length += next;
        }

        return string.Join(IdSeparator, kept) + TruncatedMarker;
    }
}
