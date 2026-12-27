using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>The finished cases of a flow with what happened to them afterwards: the refusals of people and suppliers, the requests undone, the works judged badly.</summary>
public sealed class AgentCaseReader(AppDbContext db, IAgentToolCatalog catalog, IOptions<AgentImprovementOptions> options)
{
    // From one to five: a work with one or two stars is a complaint.
    private const int BadRating = 2;

    public async Task<IReadOnlyList<AgentClosedCase>> ReadAsync(Guid orgId, Guid flowId, DateTime since, CancellationToken ct)
    {
        var runs = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && run.FlowId == flowId && !run.DryRun && run.EndedAt != null && run.EndedAt >= since)
            .OrderByDescending(run => run.EndedAt).ThenBy(run => run.Id)
            .Take(options.Value.MaxCasesPerFlow)
            .Select(run => new AgentRun
            {
                Id = run.Id,
                OrgId = run.OrgId,
                FlowId = run.FlowId,
                FlowVersionNumber = run.FlowVersionNumber,
                SubjectType = run.SubjectType,
                SubjectId = run.SubjectId,
                PropertyId = run.PropertyId,
                BookingId = run.BookingId,
                Status = run.Status,
                StatusCode = run.StatusCode,
                StartedAt = run.StartedAt,
                EndedAt = run.EndedAt,
                // Which job of a supplier opened the case is written only there.
                StateJson = run.StateJson,
            })
            .ToListAsync(ct);
        var ids = runs.Select(run => run.Id).ToList();
        if (ids.Count == 0)
            return [];

        var steps = (await db.AgentSteps.AsNoTracking()
                .Where(step => step.OrgId == orgId && ids.Contains(step.RunId))
                .Select(step => new AgentStep
                {
                    Id = step.Id,
                    RunId = step.RunId,
                    Number = step.Number,
                    StepKey = step.StepKey,
                    Tool = step.Tool,
                    InputHash = step.InputHash,
                    Outcome = step.Outcome,
                    ReasonCode = step.ReasonCode,
                })
                .ToListAsync(ct))
            .ToLookup(step => step.RunId);
        var waits = await db.AgentWaits.AsNoTracking()
            .Where(wait => wait.OrgId == orgId && ids.Contains(wait.RunId))
            .Select(wait => new AgentWait
            {
                Id = wait.Id,
                RunId = wait.RunId,
                StepKey = wait.StepKey,
                Kind = wait.Kind,
                Code = wait.Code,
                Tool = wait.Tool,
                InputHash = wait.InputHash,
                Option = wait.Option,
                ResolutionCode = wait.ResolutionCode,
                ResolvedByUserId = wait.ResolvedByUserId,
                CreatedAt = wait.CreatedAt,
            })
            .ToListAsync(ct);
        var corrections = await CorrectionsAsync(orgId, waits, ct);
        var requests = await RequestsAsync(orgId, ids, ct);
        var stays = await StaysAsync(orgId, runs, ct);
        var byRun = waits.ToLookup(wait => wait.RunId);
        return
        [
            .. runs.Select(run => new AgentClosedCase(
                run, run.BookingId is { } booking && stays.TryGetValue(booking, out var day) ? day : DateOnly.FromDateTime(RomeCalendar.ToRome(run.StartedAt).DateTime),
                [.. steps[run.Id].OrderBy(step => step.Number)], [.. byRun[run.Id]], corrections, [.. requests[run.Id]])),
        ];
    }

    private async Task<IReadOnlyDictionary<Guid, string>> CorrectionsAsync(Guid orgId, List<AgentWait> waits, CancellationToken ct)
    {
        var refused = waits.Where(wait => wait is { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Reject }).Select(wait => wait.Id).ToList();
        return refused.Count == 0
            ? new Dictionary<Guid, string>()
            : (await db.ApprovalQueueItems.AsNoTracking()
                .Where(item => item.OrgId == orgId && item.ItemType == ApprovalItemTypes.AgentAction && refused.Contains(item.ItemId) && item.Status == ApprovalStatus.Rejected
                               && item.RejectionReason != null && item.RejectionReason != "" && item.RejectionReason != ApprovalQueueRules.ExpiredReason)
                .Select(item => new { item.ItemId, item.RejectionReason })
                .ToListAsync(ct))
            .GroupBy(item => item.ItemId)
            .ToDictionary(group => group.Key, group => group.First().RejectionReason!);
    }

    private async Task<ILookup<Guid, AgentCaseRequest>> RequestsAsync(Guid orgId, List<Guid> runIds, CancellationToken ct)
    {
        var choosing = catalog.All.Where(tool => tool.Effect != AgentToolEffect.Read && tool.InputSchema.Contains("\"supplierId\"", StringComparison.Ordinal)).Select(tool => tool.Name).ToList();
        var made = (await db.AgentToolExecutions.AsNoTracking()
                .Where(row => row.OrgId == orgId && row.RunId != null && runIds.Contains(row.RunId.Value) && row.Outcome == AgentStepOutcome.Ok && choosing.Contains(row.Tool))
                .OrderBy(row => row.StartedAt)
                .Select(row => new { RunId = row.RunId!.Value, row.Tool, row.InputHash, row.ResultJson })
                .ToListAsync(ct))
            .Select(row => (row.RunId, row.Tool, row.InputHash, RequestId: AgentJson.Read<Stored>(row.ResultJson)?.Output?.ServiceRequestId))
            .Where(row => row.RequestId is not null)
            .ToList();
        var requestIds = made.Select(row => row.RequestId!.Value).Distinct().ToList();
        var ended = await db.ServiceRequests.AsNoTracking()
            .Where(request => request.OrgId == orgId && requestIds.Contains(request.Id))
            .Select(request => new
            {
                request.Id,
                request.SupplierOrgId,
                request.Status,
                request.CancelledBy,
                request.HostRating,
                request.ScheduledStartUtc,
                StayIsOff = request.BookingId != null && db.Bookings.Any(booking => booking.Id == request.BookingId && booking.OrgId == orgId && booking.Status == BookingStatus.Cancelled),
            })
            .ToDictionaryAsync(request => request.Id, ct);

        return made.Where(row => ended.ContainsKey(row.RequestId!.Value)).ToLookup(row => row.RunId, row =>
        {
            var request = ended[row.RequestId!.Value];
            // The flow itself closes a request when it gives the work to another supplier: only the last one can have been undone by a person.
            var isLast = made.Last(other => other.RunId == row.RunId).RequestId == row.RequestId;
            var end = request.Status switch
            {
                ServiceRequestStatus.Rifiutato => AgentRequestEnd.Declined,
                ServiceRequestStatus.Annullato when isLast && !request.StayIsOff && request.CancelledBy == ServiceRequestActorParty.Host => AgentRequestEnd.CancelledByHost,
                _ when request.HostRating is { } stars && stars <= BadRating => AgentRequestEnd.Complained,
                _ => AgentRequestEnd.Fine,
            };
            return new AgentCaseRequest(
                request.SupplierOrgId, request.ScheduledStartUtc is { } start ? DateOnly.FromDateTime(RomeCalendar.ToRome(start).DateTime) : null, end, row.Tool, row.InputHash)
            {
                IsDone = request.Status is ServiceRequestStatus.Completato or ServiceRequestStatus.Pagato,
            };
        });
    }

    private async Task<Dictionary<Guid, DateOnly>> StaysAsync(Guid orgId, List<AgentRun> runs, CancellationToken ct)
    {
        var ids = runs.Where(run => run.BookingId is not null).Select(run => run.BookingId!.Value).Distinct().ToList();
        return await db.Bookings.AsNoTracking()
            .Where(booking => booking.OrgId == orgId && ids.Contains(booking.Id))
            .Select(booking => new { booking.Id, booking.CheckOutDate })
            .ToDictionaryAsync(booking => booking.Id, booking => DateOnly.FromDateTime(booking.CheckOutDate), ct);
    }

    private sealed record Stored(StoredOutput? Output);

    private sealed record StoredOutput(Guid? ServiceRequestId);
}
