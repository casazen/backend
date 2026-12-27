using System.Data;
using Casazen.Core.Authorization;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Calendar.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Calendar.Services;

/// <summary>
/// How every proposal of a change of the calendar is written: only if the nights of now are still those that were seen, all the nights or none, and through the change of the
/// calendar, the one of the page, so the channel manager is told too.
/// </summary>
public sealed class CalendarProposalWriter(AppDbContext db, ICalendarChangeService changes)
{
    /// <param name="readAgain">The nights as they are when the writing begins: the portals are asked between the first reading and this one, and the calendar can move meanwhile.</param>
    public async Task<CalendarProposalOutcome> WriteAsync(
        HostScope scope, CalendarProposalMark now, Func<Task<CalendarProposalMark>> readAgain, string seen, IReadOnlyList<CalendarChangeRequest> toWrite, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(readAgain);
        ArgumentNullException.ThrowIfNull(toWrite);
        ArgumentException.ThrowIfNullOrWhiteSpace(seen);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        if (now.IsWhatWasWanted(seen))
            return CalendarProposalOutcome.AlreadyApplied;
        if (!now.Is(seen))
            return CalendarProposalOutcome.Changed;
        if (toWrite.Count == 0)
            return CalendarProposalOutcome.NothingToChange;

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (!(await readAgain()).Is(seen))
            return CalendarProposalOutcome.Changed;

        foreach (var change in CalendarChangePeriods.Together(toWrite))
            await changes.ApplyAsync(scope, change, userId, ct);
        await transaction.CommitAsync(ct);
        return CalendarProposalOutcome.Applied;
    }
}
