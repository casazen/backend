using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>Looks at the first cases of the versions a person accepted, and puts the one before back in use when things get worse.</summary>
public sealed class AgentImprovementObserver(
    AppDbContext db, IAgentFlowService flows, IAgentNoticePublisher publisher, AgentSolvedErrors solved, IOptions<AgentImprovementOptions> options, TimeProvider clock,
    ILogger<AgentImprovementObserver> logger)
{
    public async Task ObserveAsync(Guid orgId, CancellationToken ct)
    {
        await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db, PostgresAdvisoryLocks.Scope.AgentImprovementWatch, orgId.ToString("N"), ct);
        if (turn is null)
            return;

        var ids = await db.AgentCandidates.AsNoTracking()
            .Where(row => row.OrgId == orgId && row.Status == AgentCandidateStatus.Applied && row.ObserveUntil != null)
            .OrderBy(row => row.DecidedAt)
            .Select(row => row.Id)
            .ToListAsync(ct);
        foreach (var id in ids)
        {
            db.ChangeTracker.Clear();
            await LookAtAsync(await db.AgentCandidates.FirstAsync(row => row.OrgId == orgId && row.Id == id, ct), ct);
        }
    }

    private async Task LookAtAsync(AgentCandidate candidate, CancellationToken ct)
    {
        var flow = await db.AgentFlows.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == candidate.OrgId && row.Id == candidate.FlowId && row.DeletedAt == null, ct);
        if (flow is null || flow.ActiveVersion != candidate.AppliedVersion)
        {
            await EndAsync(candidate, AgentCandidateStatus.Applied, AgentImprovementEndings.ChangedByPerson, ct);
            return;
        }

        var accepted = candidate.DecidedAt ?? candidate.UpdatedAt;
        var before = await CountAsync(candidate, candidate.BaseVersion, accepted.AddDays(-options.Value.WindowDays), ct);
        var after = await CountAsync(candidate, candidate.AppliedVersion!.Value, accepted, ct);
        switch (AgentImprovementWatch.Decide(before, after, candidate.ObserveUntil!.Value, clock.GetUtcNow().UtcDateTime))
        {
            case AgentWatchDecision.Confirm when AgentImprovementResults.FromStored(candidate.ResultsJson) is { Saving: { } saving } results && after.TokensPerCase is { } measured:
                candidate.ResultsJson = (results with
                {
                    Saving = saving with { Measured = measured },
                    What = AgentImprovementTexts.Of(saving.Ends ? "AgentLessAiHeldWhole" : "AgentLessAiHeldReads", saving.Before, measured),
                }).ToJson();
                if (measured >= saving.Before)
                {
                    logger.LogInformation("Version {Version} of agent flow {FlowId} in org {OrgId} takes {After} tokens for a case, {Before} before: it saves nothing", candidate.AppliedVersion, flow.Id, flow.OrgId, measured, saving.Before);
                    await GoBackAsync(candidate, flow, AgentImprovementEndings.NoSaving, ct);
                    break;
                }

                await solved.AddAsync(candidate, ct);
                await EndAsync(candidate, AgentCandidateStatus.Applied, AgentImprovementEndings.Confirmed, ct);
                break;
            case AgentWatchDecision.Confirm:
                await solved.AddAsync(candidate, ct);
                await EndAsync(candidate, AgentCandidateStatus.Applied, AgentImprovementEndings.Confirmed, ct);
                break;
            case AgentWatchDecision.GoBack:
                logger.LogWarning(
                    "Version {Version} of agent flow {FlowId} in org {OrgId} does worse than version {Base}: {After} cases out of {AfterTotal} left to a person, {Before} out of {BeforeTotal} before",
                    candidate.AppliedVersion, flow.Id, flow.OrgId, candidate.BaseVersion, after.ToPerson, after.Total, before.ToPerson, before.Total);
                await GoBackAsync(candidate, flow, after.Violations > before.Violations ? AgentImprovementEndings.Violation : AgentImprovementEndings.MoreToPerson, ct);
                break;
        }
    }

    private async Task GoBackAsync(AgentCandidate candidate, AgentFlow flow, string why, CancellationToken ct)
    {
        AgentFlowNotice notice;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await flows.RestoreAsync(flow.OrgId, flow.OwnerUserId, flow.Id, candidate.BaseVersion, ct);
            notice = await TellAsync(candidate, flow, AgentFlowNoticeStatus.Applied, "AgentImprovementWentBack", why, ct);
            await transaction.CommitAsync(ct);
        }
        catch (DomainException ex)
        {
            // The version before cannot work any more: a flow that does harm stops, and the person chooses.
            logger.LogWarning("Agent flow {FlowId} of org {OrgId} cannot go back to version {Version} and stops: {Code}", flow.Id, flow.OrgId, candidate.BaseVersion, ex.Code);
            db.ChangeTracker.Clear();
            var row = await db.AgentFlows.FirstAsync(one => one.OrgId == flow.OrgId && one.Id == flow.Id, ct);
            if (row.Status == AgentFlowStatus.Active)
                (row.Status, row.AttentionCode, row.UpdatedAt) = (AgentFlowStatus.NeedsAttention, AgentImprovementReasons.Worse, clock.GetUtcNow().UtcDateTime);
            notice = await TellAsync(candidate, flow, AgentFlowNoticeStatus.Stopped, "AgentImprovementStopped", why, ct);
        }

        await publisher.PublishAsync(notice.UserId, notice.Id, ct);
    }

    private async Task<AgentFlowNotice> TellAsync(AgentCandidate candidate, AgentFlow flow, AgentFlowNoticeStatus status, string key, string why, CancellationToken ct)
    {
        var isBack = status == AgentFlowNoticeStatus.Applied;
        var active = isBack ? candidate.BaseVersion : candidate.AppliedVersion!.Value;
        var notice = new AgentFlowNotice
        {
            OrgId = flow.OrgId,
            FlowId = flow.Id,
            FromVersion = candidate.AppliedVersion!.Value,
            ToVersion = active,
            ItemsJson = AgentJson.Serialize(new[]
            {
                new AgentNoticeItem(
                    AgentImprovementTexts.Of("AgentImprovementNoticeTitle"),
                    AgentImprovementTexts.Of(key + why switch { AgentImprovementEndings.Violation => "Violation", AgentImprovementEndings.NoSaving => "NoSaving", _ => string.Empty }, candidate.AppliedVersion!.Value, candidate.BaseVersion)),
            }),
            UserId = flow.OwnerUserId,
            Status = status,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.AgentFlowNotices.Add(notice);
        await EndAsync(await db.AgentCandidates.FirstAsync(row => row.OrgId == candidate.OrgId && row.Id == candidate.Id, ct), AgentCandidateStatus.RolledBack, why, ct);
        return notice;
    }

    private async Task EndAsync(AgentCandidate candidate, AgentCandidateStatus status, string ending, CancellationToken ct)
    {
        candidate.Status = status;
        candidate.ObserveUntil = null;
        candidate.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        candidate.ResultsJson = (AgentImprovementResults.FromStored(candidate.ResultsJson) with { Ending = ending }).ToJson();
        await db.SaveChangesAsync(ct);
    }

    private async Task<AgentRunTally> CountAsync(AgentCandidate candidate, int version, DateTime since, CancellationToken ct)
    {
        var ended = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == candidate.OrgId && run.FlowId == candidate.FlowId && run.FlowVersionNumber == version && !run.DryRun && run.EndedAt != null && run.EndedAt >= since
                          && run.Status != AgentRunStatus.Cancelled)
            .OrderBy(run => run.EndedAt)
            .Select(run => new { run.Id, run.Status, run.StatusCode, run.TokensUsed })
            .ToListAsync(ct);
        var ids = ended.Select(run => run.Id).ToList();
        var forbidden = AgentErrorKinds.Violations.ToList();
        var violations = await db.AgentSteps.AsNoTracking()
            .Where(step => step.OrgId == candidate.OrgId && ids.Contains(step.RunId) && step.ReasonCode != null && forbidden.Contains(step.ReasonCode))
            .Select(step => step.RunId).Distinct().CountAsync(ct);

        // No credit or a stay that is gone say nothing about a version: the case is not counted at all.
        var counted = ended.Where(run => run.Status == AgentRunStatus.Done || AgentErrorKinds.Of(run.StatusCode) is not null).ToList();
        return new AgentRunTally(counted.Count, counted.Count(run => run.Status != AgentRunStatus.Done), violations)
        {
            TokensPerCase = counted.Count == 0 ? null : (int)Math.Round(counted.Average(run => run.TokensUsed)),
        };
    }
}
