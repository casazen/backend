using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// What the agents remember of a guest: the state, the questions and the results of the runs about their stays are emptied, the lines of the history stay with their codes
/// and dates; memories, test cases and lessons born from them go. It works with the engine off too, and stages everything on the context of the caller.
/// </summary>
internal static class AgentGuestDataEraser
{
    public const string BookingSubject = "booking";
    public const string GuestSubject = "guest";

    public static async Task<int> EraseAsync(AppDbContext db, Guid guestId, DateTime now, CancellationToken ct)
    {
        var bookings = await db.Bookings.Where(b => b.GuestId == guestId).Select(b => b.Id).ToListAsync(ct);
        var runs = await db.AgentRuns
            .Where(r => (r.BookingId != null && bookings.Contains(r.BookingId.Value))
                        || (r.SubjectType == BookingSubject && bookings.Contains(r.SubjectId))
                        || (r.SubjectType == GuestSubject && r.SubjectId == guestId))
            .ToListAsync(ct);
        var runIds = runs.Select(r => r.Id).ToList();

        var changed = 0;
        foreach (var run in runs.Where(r => r.IsActive || r.StateJson != AgentRunState.Empty))
        {
            if (run.IsActive)
            {
                run.Status = AgentRunStatus.Cancelled;
                run.StatusCode = AgentReasons.SubjectGone;
                run.EndedAt = now;
                run.NextStepAt = null;
            }

            run.StateJson = AgentRunState.Empty;
            changed++;
        }

        if (runIds.Count > 0)
        {
            foreach (var step in await db.AgentSteps
                         .Where(s => runIds.Contains(s.RunId) && (s.InputJson != null || s.OutputJson != null || s.DetailJson != null || s.EvidenceJson != null))
                         .ToListAsync(ct))
            {
                step.InputJson = step.OutputJson = step.DetailJson = step.EvidenceJson = null;
                changed++;
            }

            foreach (var wait in await db.AgentWaits
                         .Where(w => runIds.Contains(w.RunId) && (w.QuestionJson != null || w.ValueJson != null || w.ResolvedAt == null))
                         .ToListAsync(ct))
            {
                wait.QuestionJson = wait.ValueJson = null;
                if (wait.ResolvedAt is null)
                {
                    wait.ResolvedAt = now;
                    wait.ResolutionCode = AgentReasons.SubjectGone;
                }

                changed++;
            }

            // The question went to the approval queue with the same words.
            foreach (var item in await db.ApprovalQueueItems
                         .Where(i => i.ItemType == ApprovalItemTypes.AgentAction && db.AgentWaits.Any(w => w.Id == i.ItemId && runIds.Contains(w.RunId))
                                     && (i.ContentText != "" || i.EditedContentText != null || i.RejectionReason != null || i.Status == ApprovalStatus.Pending))
                         .ToListAsync(ct))
            {
                item.ContentText = string.Empty;
                item.EditedContentText = item.RejectionReason = null;
                if (item.Status == ApprovalStatus.Pending)
                    item.Status = ApprovalStatus.Expired;
                changed++;
            }

            foreach (var execution in await db.AgentToolExecutions.Where(e => e.RunId != null && runIds.Contains(e.RunId.Value) && e.ResultJson != null).ToListAsync(ct))
            {
                execution.ResultJson = null;
                changed++;
            }

            changed += Remove(db, await db.AgentLessons.Where(l => l.RunId != null && runIds.Contains(l.RunId.Value)).ToListAsync(ct));
        }

        changed += Remove(db, await db.AgentMemories
            .Where(m => m.SubjectId != null
                        && ((m.SubjectType == GuestSubject && m.SubjectId == guestId) || (m.SubjectType == BookingSubject && bookings.Contains(m.SubjectId.Value))))
            .ToListAsync(ct));
        changed += Remove(db, await db.AgentTestCases
            .Where(c => (c.SourceBookingId != null && bookings.Contains(c.SourceBookingId.Value)) || (c.SourceSubjectType == GuestSubject && c.SourceSubjectId == guestId))
            .ToListAsync(ct));
        return changed;
    }

    private static int Remove<TEntity>(AppDbContext db, List<TEntity> rows)
        where TEntity : class
    {
        db.RemoveRange(rows);
        return rows.Count;
    }
}
