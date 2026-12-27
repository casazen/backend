using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// What the automations already did for one stay, read from the register of the writes. It holds the facts no other part of CasaZen keeps: up to how much a price has the yes of a
/// person, when the supplier was asked for the proof, which guest was told. A tool says them by returning <c>serviceRequestId</c>, <c>amount</c> and <c>notice</c>.
/// </summary>
public sealed class AgentCaseLog(AppDbContext db)
{
    /// <param name="until">Leaves out what was done and answered after this moment.</param>
    public async Task<AgentCaseHistory> ReadAsync(Guid orgId, Guid bookingId, Guid? runId, DateTime? until, CancellationToken ct)
    {
        var runs = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && run.BookingId == bookingId)
            .Select(run => new { run.Id, run.FlowId, run.Status, run.StatusCode })
            .ToListAsync(ct);
        var ids = runs.Select(run => run.Id).ToList();
        var rows = ids.Count == 0
            ? []
            : await db.AgentToolExecutions.AsNoTracking()
                .Where(row => row.OrgId == orgId && row.Outcome == AgentStepOutcome.Ok && row.RunId != null && ids.Contains(row.RunId.Value))
                .OrderBy(row => row.StartedAt)
                .Select(row => new { row.RunId, row.Tool, row.ResultJson, At = row.CompletedAt ?? row.StartedAt })
                .ToListAsync(ct);
        var done = rows.Where(row => until is null || row.At <= until).Select(row => new AgentCaseAction(row.RunId!.Value, row.Tool, row.At, AgentCaseFacts.Of(row.ResultJson))).ToList();

        var flow = runs.FirstOrDefault(run => run.Id == runId)?.FlowId;
        var leftToPerson = runs.Any(run => run.Id != runId && run.FlowId == flow && (run.Status == AgentRunStatus.HandedOver || run.StatusCode == AgentReasons.CancelledByPerson));
        var answers = ids.Count == 0
            ? []
            : await db.AgentWaits.AsNoTracking()
                .Where(wait => wait.OrgId == orgId && ids.Contains(wait.RunId) && (wait.Option == AgentAnswerOptions.Approve || wait.Option == AgentAnswerOptions.Reject)
                    && (until == null || wait.ResolvedAt <= until))
                .Select(wait => new { wait.Tool, wait.Code, wait.Option })
                .ToListAsync(ct);
        return new AgentCaseHistory(
            done,
            answers.Where(answer => answer is { Tool: not null, Option: AgentAnswerOptions.Reject }).Select(answer => answer.Tool!).ToHashSet(StringComparer.Ordinal),
            answers.Where(answer => answer.Option == AgentAnswerOptions.Reject).Select(answer => answer.Code).ToHashSet(StringComparer.Ordinal),
            answers.Where(answer => answer is { Tool: null, Option: AgentAnswerOptions.Approve }).Select(answer => answer.Code).ToHashSet(StringComparer.Ordinal),
            leftToPerson && done.All(action => action.RunId != runId));
    }
}

public sealed record AgentCaseFacts(Guid? ServiceRequestId, decimal? Amount, string? Notice)
{
    /// <param name="resultJson">What the register of the writes kept of one of them.</param>
    public static AgentCaseFacts Of(string? resultJson) => AgentJson.Read<Stored>(resultJson)?.Output ?? new AgentCaseFacts(null, null, null);

    private sealed record Stored(AgentCaseFacts? Output);
}

public sealed record AgentCaseAction(Guid RunId, string Tool, DateTime At, AgentCaseFacts Facts);

/// <summary>
/// <paramref name="RefusedTools"/>: the actions a person said no to. <paramref name="RefusedQuestions"/>: the questions it said no to, by their code.
/// <paramref name="AcceptedByPerson"/>: the questions of the automation itself it said yes to.
/// <paramref name="LeftToPerson"/>: the same automation already left this case to a person, who has not said yes to
/// anything since.
/// </summary>
public sealed record AgentCaseHistory(
    IReadOnlyList<AgentCaseAction> Actions, IReadOnlySet<string> RefusedTools, IReadOnlySet<string> RefusedQuestions, IReadOnlySet<string> AcceptedByPerson, bool LeftToPerson)
{
    public decimal ApprovedAmount(Guid serviceRequestId) =>
        Actions.Where(action => action.Facts.ServiceRequestId == serviceRequestId).Select(action => action.Facts.Amount ?? 0m).DefaultIfEmpty(0m).Max();

    public DateTime? LastAt(string tool, Guid serviceRequestId) =>
        Actions.LastOrDefault(action => action.Tool == tool && action.Facts.ServiceRequestId == serviceRequestId)?.At;

    public bool WasTold(string tool, string notice) => Actions.Any(action => action.Tool == tool && action.Facts.Notice == notice);
}
