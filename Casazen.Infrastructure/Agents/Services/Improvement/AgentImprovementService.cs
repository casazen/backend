using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

public sealed class AgentImprovementService(AppDbContext db, IAgentReachReader reaches, IAgentFlowService flows, AgentFlowsInUse inUse, AgentLessonBook lessons, IAgentSubjects subjects, TimeProvider clock)
    : IAgentImprovements
{
    private const int MaxImprovements = 50;

    public async Task<IReadOnlyList<AgentImprovementView>> ListAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var reach = await reaches.ReachAsync(orgId, userId, ct) ?? throw AgentErrors.NoAccess();
        var rows = (await db.AgentCandidates.AsNoTracking()
                .Where(candidate => candidate.OrgId == orgId && candidate.Status == AgentCandidateStatus.Proposed)
                .Join(db.AgentFlows.AsNoTracking().Where(flow => flow.OrgId == orgId && flow.DeletedAt == null), candidate => candidate.FlowId, flow => flow.Id, (candidate, flow) => new { candidate, flow })
                .Where(row => row.candidate.BaseVersion == row.flow.ActiveVersion)
                .OrderByDescending(row => row.candidate.CreatedAt).ThenBy(row => row.candidate.Id)
                .Take(MaxImprovements)
                .ToListAsync(ct))
            .Where(row => AgentFlowRules.CanSee(row.flow, userId, reach))
            .ToList();
        if (rows.Count == 0)
            return [];

        var suppliers = await inUse.SuppliersAsync(orgId, ct);
        var views = new List<AgentImprovementView>();
        foreach (var row in rows)
        {
            var before = await db.AgentFlowVersions.AsNoTracking()
                .Where(version => version.OrgId == orgId && version.FlowId == row.flow.Id && version.Number == row.candidate.BaseVersion)
                .Select(version => version.DefinitionJson)
                .FirstOrDefaultAsync(ct);
            if (before is null || AgentFlowDefinition.FromStored(before) is not { } old || AgentFlowDefinition.FromStored(row.candidate.DefinitionJson) is not { } next)
                continue;

            var results = AgentImprovementResults.FromStored(row.candidate.ResultsJson);
            if (results.What is { } what)
                results = results with { What = new AgentFlowText(AgentMentions.Readable(what.It, suppliers), AgentMentions.Readable(what.En, suppliers)) };

            // The numbers are those of the whole comparison; the single cases only those of the houses the person sees.
            var cases = results.Counted().Where(one => reach.Reaches(one.PropertyId)).ToList();
            var labels = await subjects.LabelsAsync(orgId, [.. cases.Select(one => new AgentSubject(one.SubjectType, one.SubjectId, one.PropertyId, one.BookingId))], ct);
            views.Add(new AgentImprovementView(
                row.candidate, row.flow.Name, row.flow.LastVersion + 1, AgentFlowRules.CanEdit(row.flow, userId, reach), results,
                results.SupplierId is { } supplier ? suppliers.GetValueOrDefault(supplier) : null, Readable(old, suppliers), Readable(next, suppliers),
                [.. cases.Select(one => new AgentImprovementCaseView(one, labels.GetValueOrDefault(one.SubjectId)))]));
        }

        return views;
    }

    public async Task<int> AcceptAsync(Guid orgId, string userId, Guid improvementId, CancellationToken ct)
    {
        var candidate = await DecidableAsync(orgId, userId, improvementId, ct);
        if (await inUse.FindAsync(orgId, candidate.FlowId, ct) is not { } used || used.Version.Number != candidate.BaseVersion
            || AgentFlowDefinition.FromStored(candidate.DefinitionJson) is not { } next
            || (AgentImprovementResults.FromStored(candidate.ResultsJson).Saving is not null
                ? AgentWayGuard.Problems(used.Definition, next)
                : AgentImprovementGuard.Problems(used.Definition, next, (await inUse.SuppliersAsync(orgId, ct)).Keys.ToHashSet())).Count > 0)
        {
            await CloseAsync(candidate, userId, AgentCandidateStatus.Stale, ct);
            throw AgentErrors.ImprovementStale();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (!await CloseAsync(candidate, userId, AgentCandidateStatus.Applied, ct))
                throw AgentErrors.ImprovementStale();

            var version = (await flows.AddVersionAsync(
                orgId, userId, candidate.FlowId, new AgentVersionDraft(next, AgentImprovementReasons.Version, candidate.BaseVersion, AgentVersionAuthor.System, used.Scripts), ct)).Version.Number;
            await db.AgentCandidates.Where(row => row.OrgId == orgId && row.Id == candidate.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.AppliedVersion, version).SetProperty(row => row.ObserveUntil, now.AddDays(AgentImprovementWatch.Days)), ct);
            await lessons.CloseAsync(orgId, candidate.FlowId, candidate.Signature!, AgentLessonStatus.Applied, ct);
            await transaction.CommitAsync(ct);
            return version;
        }
        catch (DomainConflictException ex) when (ex.Code == "flow_version_conflict")
        {
            await CloseAsync(candidate, userId, AgentCandidateStatus.Stale, ct);
            throw AgentErrors.ImprovementStale();
        }
    }

    public async Task DismissAsync(Guid orgId, string userId, Guid improvementId, CancellationToken ct)
    {
        var candidate = await DecidableAsync(orgId, userId, improvementId, ct);
        if (!await CloseAsync(candidate, userId, AgentCandidateStatus.Rejected, ct))
            throw AgentErrors.ImprovementStale();

        await lessons.CloseAsync(orgId, candidate.FlowId, candidate.Signature!, AgentLessonStatus.Dismissed, ct);
    }

    private async Task<AgentCandidate> DecidableAsync(Guid orgId, string userId, Guid improvementId, CancellationToken ct)
    {
        var reach = await reaches.ReachAsync(orgId, userId, ct) ?? throw AgentErrors.NoAccess();
        var candidate = await db.AgentCandidates.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == improvementId, ct);
        var flow = candidate is null ? null : await db.AgentFlows.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == candidate.FlowId && row.DeletedAt == null, ct);
        if (candidate is null || flow is null || !AgentFlowRules.CanSee(flow, userId, reach))
            throw AgentErrors.ImprovementNotFound();
        if (!AgentFlowRules.CanEdit(flow, userId, reach))
            throw AgentErrors.NotYours();

        return candidate.Status == AgentCandidateStatus.Proposed ? candidate : throw AgentErrors.ImprovementStale();
    }

    // Two people may answer together: only the first one finds it still open.
    private async Task<bool> CloseAsync(AgentCandidate candidate, string userId, AgentCandidateStatus status, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return await db.AgentCandidates
            .Where(row => row.OrgId == candidate.OrgId && row.Id == candidate.Id && row.Status == AgentCandidateStatus.Proposed)
            .ExecuteUpdateAsync(
                set => set.SetProperty(row => row.Status, status).SetProperty(row => row.DecidedByUserId, userId).SetProperty(row => row.DecidedAt, now).SetProperty(row => row.UpdatedAt, now), ct) == 1;
    }

    private static AgentFlowDefinition Readable(AgentFlowDefinition definition, IReadOnlyDictionary<Guid, string> suppliers) =>
        definition with { Steps = [.. definition.Steps.Select(step => step.Message is { } message ? step with { Message = AgentMentions.Readable(message, suppliers) } : step)] };
}
