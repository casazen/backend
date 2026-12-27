using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Search;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// What the agents remember of a guest: the state, the questions and the results of the runs about their stays are emptied, the lines of the history stay with their codes
/// and dates; memories, test cases and lessons born from them go. It works with the engine off too, and stages everything on the context of the caller.
/// </summary>
internal static partial class AgentGuestDataEraser
{
    public const string BookingSubject = "booking";
    public const string GuestSubject = "guest";

    // Without the prefix of the country, which people leave out.
    private const int PhoneDigits = 9;
    private const int ShortestPhone = 7;

    /// <summary>To be called while the guest still has a name and contacts.</summary>
    public static async Task<int> EraseAsync(AppDbContext db, Guest guest, DateTime now, CancellationToken ct)
    {
        var guestId = guest.Id;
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

            changed += await EmptyApprovalsAsync(db, item => db.AgentWaits.Any(w => w.Id == item.ItemId && runIds.Contains(w.RunId)), ct);

            foreach (var execution in await db.AgentToolExecutions.Where(e => e.RunId != null && runIds.Contains(e.RunId.Value) && e.ResultJson != null).ToListAsync(ct))
            {
                execution.ResultJson = null;
                changed++;
            }

            changed += Remove(db, await db.AgentLessons.Where(l => l.RunId != null && runIds.Contains(l.RunId.Value)).ToListAsync(ct));
        }

        changed += await EraseRequestsAsync(db, guest, bookings, ct);
        changed += await EraseExperiencesAsync(db, guest, ct);
        changed += await EraseMemoriesAsync(db, guest, bookings, ct);
        changed += Remove(db, await db.AgentTestCases
            .Where(c => (c.SourceBookingId != null && bookings.Contains(c.SourceBookingId.Value)) || (c.SourceSubjectType == GuestSubject && c.SourceSubjectId == guestId))
            .ToListAsync(ct));
        return changed;
    }

    // What a person asked the Builder, or an assistant connected from outside, about this guest. The words are encrypted: which requests they are is only known by reading them.
    // A booking that was never made has no identifier to look for: only the name and the contacts say whose data they are.
    private static async Task<int> EraseRequestsAsync(AppDbContext db, Guest guest, List<Guid> bookings, CancellationToken ct)
    {
        var ids = bookings.Append(guest.Id).Select(id => id.ToString("D")).ToList();
        var words = WordsOf(guest);
        var requests = (await db.AgentRequests.Where(request => request.OrgId == guest.OrgId).ToListAsync(ct))
            .Where(request => ids.Any(id => request.StateJson.Contains(id, StringComparison.OrdinalIgnoreCase)) || Speaks($"{request.Text} {JsonEscape().Replace(request.StateJson, " ")}", words))
            .ToList();
        if (requests.Count == 0)
            return 0;

        var requestIds = requests.Select(request => request.Id).ToList();
        var orgId = requests[0].OrgId;
        var executions = (await db.AgentToolExecutions.Where(execution => execution.OrgId == orgId && execution.RunId == null && execution.ResultJson != null).ToListAsync(ct))
            .Where(execution => AgentRequestAction.RequestOf(execution.Key) is { } id && requestIds.Contains(id))
            .ToList();
        foreach (var execution in executions)
            execution.ResultJson = null;

        return executions.Count + await EmptyApprovalsAsync(db, item => requestIds.Contains(item.ItemId), ct) + Remove(db, requests);
    }

    // A memory about the organization, a house or a supplier is written by a person or learnt from a case, and goes to the AI at every run: it can name a guest, and only
    // its words say so. They are encrypted, as the ones of the requests.
    private static async Task<int> EraseMemoriesAsync(AppDbContext db, Guest guest, List<Guid> bookings, CancellationToken ct)
    {
        var words = WordsOf(guest);
        return Remove(db, [.. (await db.AgentMemories.Where(memory => memory.OrgId == guest.OrgId).ToListAsync(ct))
            .Where(memory => (memory.SubjectId is { } subject
                              && ((memory.SubjectType == GuestSubject && subject == guest.Id) || (memory.SubjectType == BookingSubject && bookings.Contains(subject))))
                             || Speaks(SaidBy(memory), words))]);
    }

    // The words as they were written, and the stored text too: a letter with an accent can be kept there as an escape.
    private static string SaidBy(AgentMemory memory)
    {
        var value = AgentMemoryValue.FromStored(memory.Value);
        return $"{memory.Key} {value.Text} {string.Join(' ', value.Facts?.Values ?? [])} {JsonEscape().Replace(memory.Value, " ")}";
    }

    // The names were taken out before anything was kept: this is for the ones nobody could recognise as a name.
    private static async Task<int> EraseExperiencesAsync(AppDbContext db, Guest guest, CancellationToken ct)
    {
        var words = WordsOf(guest);
        var signals = (await db.AgentBuilderSignals.Where(signal => signal.OrgId == guest.OrgId && signal.Kind == AgentBuilderSignalKind.Answer).ToListAsync(ct))
            .Where(signal => Speaks($"{signal.Question} {signal.Answer}", words)).ToList();
        return Remove(db, signals) + Remove(db, [.. (await db.AgentBuilderExperiences.Where(experience => experience.OrgId == guest.OrgId).ToListAsync(ct))
            .Where(experience => Speaks($"{experience.Asked} {JsonEscape().Replace(experience.PlanJson ?? string.Empty, " ")}", words))]);
    }

    private static List<string> WordsOf(Guest guest)
    {
        var (first, last) = (SearchText.Fold(guest.FirstName), SearchText.Fold(guest.LastName));
        var phone = string.Concat(guest.PhoneNumber.Where(char.IsAsciiDigit));
        var words = new List<string>();
        if (SearchText.Fold(guest.Email) is { Length: > 0 } email)
            words.Add($" {email} ");
        if (first.Length > 0 && last.Length > 0)
            words.AddRange([$" {first} {last} ", $" {last} {first} "]);
        if (phone.Length >= ShortestPhone)
            words.Add(phone[^Math.Min(phone.Length, PhoneDigits)..]);
        return words;
    }

    private static bool Speaks(string text, List<string> words)
    {
        var folded = $" {SearchText.Fold(text)} ";
        var numbers = BetweenDigits().Replace(folded, string.Empty);
        return words.Any(word => folded.Contains(word, StringComparison.Ordinal) || (char.IsAsciiDigit(word[0]) && numbers.Contains(word, StringComparison.Ordinal)));
    }

    // A new line in JSON is a letter after a backslash, and would become part of the word that follows.
    [GeneratedRegex(@"\\(u[0-9a-fA-F]{4}|.)")]
    private static partial Regex JsonEscape();

    [GeneratedRegex("(?<=[0-9]) (?=[0-9])")]
    private static partial Regex BetweenDigits();

    // The question went to the approval queue with the same words.
    private static async Task<int> EmptyApprovalsAsync(AppDbContext db, Expression<Func<ApprovalQueueItem, bool>> isAbout, CancellationToken ct)
    {
        var items = await db.ApprovalQueueItems
            .Where(i => i.ItemType == ApprovalItemTypes.AgentAction
                        && (i.ContentText != "" || i.EditedContentText != null || i.RejectionReason != null || i.Status == ApprovalStatus.Pending))
            .Where(isAbout)
            .ToListAsync(ct);
        foreach (var item in items)
        {
            item.ContentText = string.Empty;
            item.EditedContentText = item.RejectionReason = null;
            if (item.Status == ApprovalStatus.Pending)
                item.Status = ApprovalStatus.Expired;
        }

        return items.Count;
    }

    private static int Remove<TEntity>(AppDbContext db, List<TEntity> rows)
        where TEntity : class
    {
        db.RemoveRange(rows);
        return rows.Count;
    }
}
