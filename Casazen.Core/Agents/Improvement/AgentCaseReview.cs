using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

public enum AgentRequestEnd
{
    Fine,
    Declined,
    CancelledByHost,
    Complained,
}

/// <summary>A request to a supplier made by a run, and how it ended in the world.</summary>
/// <param name="Tool">The action that made it, with the fingerprint of its input.</param>
public sealed record AgentCaseRequest(Guid SupplierId, DateOnly? Day, AgentRequestEnd End, string Tool, string ActionHash)
{
    /// <summary>The supplier did the work.</summary>
    public bool IsDone { get; init; }
}

/// <summary>A run that is over, with everything that says whether it went well.</summary>
/// <param name="Corrections">What the person wrote while refusing, by the wait it answers.</param>
public sealed record AgentClosedCase(
    AgentRun Run, DateOnly? Day, IReadOnlyList<AgentStep> Steps, IReadOnlyList<AgentWait> Waits, IReadOnlyDictionary<Guid, string> Corrections, IReadOnlyList<AgentCaseRequest> Requests);

public sealed record AgentErrorSignal(AgentErrorKind Kind, string Code, string? Tool, AgentLessonFacts Facts, AgentLessonFix Fix)
{
    public bool IsCorrection => Fix.Correction is { Length: > 0 };
}

/// <summary>
/// Reads the mistakes of a case from what happened: an action that failed, a proposal refused or corrected, a request declined or undone, a goal that was missed, a case a person
/// took over. What a model thinks of its own work is never read.
/// </summary>
public static class AgentCaseReview
{
    public static IReadOnlyList<AgentErrorSignal> SignalsOf(AgentClosedCase closed)
    {
        ArgumentNullException.ThrowIfNull(closed);

        var run = closed.Run;
        var job = AgentRunState.CaseOf(run).ServiceRequestId;
        var found = new Dictionary<string, AgentErrorSignal>(StringComparer.Ordinal);
        foreach (var wait in closed.Waits.Where(wait => wait is { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Reject, ResolvedByUserId: not null }))
        {
            Add(
                AgentReasons.ConfirmRejected, wait.Tool, wait.StepKey, wait.InputHash,
                fix: closed.Corrections.TryGetValue(wait.Id, out var said) && !string.IsNullOrWhiteSpace(said) ? new AgentLessonFix(AgentLessonFix.PersonSaid, said.Trim()) : null);
        }

        foreach (var request in closed.Requests)
        {
            var code = request.End switch
            {
                AgentRequestEnd.Declined => AgentLessonCodes.SupplierDeclined,
                AgentRequestEnd.CancelledByHost => AgentLessonCodes.ActionUndone,
                AgentRequestEnd.Complained => AgentLessonCodes.WorkComplained,
                _ => null,
            };
            if (code is not null)
                Add(code, request.Tool, StepOf(closed, request.ActionHash), request.ActionHash, request.Day, request.SupplierId);
        }

        if (run.Status is AgentRunStatus.HandedOver or AgentRunStatus.Failed or AgentRunStatus.Cancelled)
            ReadEnd();

        return [.. found.Values];

        void ReadEnd()
        {
            // An error the flow got over by itself is not one: these count only when the case did not get to its end.
            foreach (var step in closed.Steps.Where(step => step is { Tool: not null, Outcome: AgentStepOutcome.Failed or AgentStepOutcome.Rejected, ReasonCode: not null }))
            {
                var later = closed.Steps.Any(other => other.Number > step.Number && other.StepKey == step.StepKey && other.Tool == step.Tool && other.Outcome == AgentStepOutcome.Ok);
                if (!later && step.ReasonCode != AgentReasons.ConfirmRejected)
                    Add(step.ReasonCode!, step.Tool, step.StepKey, step.InputHash);
            }

            // A refusal, a request that went wrong or an action that failed already says why the case was left to a person.
            if (found.Count > 0)
                return;

            var asked = closed.Waits.OrderBy(wait => wait.CreatedAt).LastOrDefault(wait => wait.ResolutionCode == run.StatusCode);
            var last = closed.Steps.OrderBy(step => step.Number).LastOrDefault();
            Add(run.StatusCode, asked?.Tool, asked?.StepKey ?? last?.StepKey, asked?.InputHash);
        }

        void Add(string? code, string? tool, string? stepKey, string? actionHash, DateOnly? day = null, Guid? supplierId = null, AgentLessonFix? fix = null)
        {
            if (AgentErrorKinds.Of(code) is not { } kind || code!.Length > AgentLesson.ConditionMaxLength)
                return;

            var signature = AgentLessonSignature.ProblemOf(kind, tool, code);
            if (found.TryGetValue(signature, out var known) && (known.IsCorrection || fix?.Correction is null))
                return;

            var facts = new AgentLessonFacts(code, run.SubjectType, run.SubjectId, run.EndedAt ?? run.StartedAt)
            {
                StepKey = stepKey,
                Weekday = (day ?? closed.Day) is { } date ? WeekdayOf(date) : null,
                SupplierId = supplierId ?? closed.Requests.LastOrDefault(request => request.ActionHash == actionHash)?.SupplierId,
                PropertyId = run.PropertyId,
                BookingId = run.BookingId,
                ServiceRequestId = job,
                ActionHash = actionHash,
            };
            found[signature] = new AgentErrorSignal(kind, code, tool, facts, fix ?? AgentLessonFix.Of(kind, code));
        }
    }

    public static int WeekdayOf(DateOnly date) => date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;

    private static string? StepOf(AgentClosedCase closed, string actionHash) => closed.Steps.FirstOrDefault(step => step.InputHash == actionHash)?.StepKey;
}
