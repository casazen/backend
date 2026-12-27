using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// Who to name next to what a run left outside its own pages, a message or a «To do»: read once for the whole page, and only among the runs of the organization that reads.
/// A run of another organization, or one that is not there any more, has no name here and is no error.
/// </summary>
internal sealed class AgentRunNames
{
    private readonly Dictionary<Guid, string> _flows;
    private readonly ILookup<Guid, AgentLine> _agents;

    private AgentRunNames(Dictionary<Guid, string> flows, ILookup<Guid, AgentLine> agents) => (_flows, _agents) = (flows, agents);

    public static AgentRunNames None { get; } = new([], Array.Empty<AgentLine>().ToLookup(line => line.RunId));

    public static async Task<AgentRunNames> ReadAsync(AppDbContext db, Guid orgId, IEnumerable<Guid?> runIds, bool withAgents, CancellationToken ct)
    {
        var ids = runIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
            return None;

        var flows = await db.AgentRuns.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(run => run.OrgId == orgId && ids.Contains(run.Id))
            .Join(
                db.AgentFlows.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(flow => flow.OrgId == orgId),
                run => run.FlowId,
                flow => flow.Id,
                (run, flow) => new { run.Id, flow.Name })
            .ToDictionaryAsync(row => row.Id, row => row.Name, ct);
        if (!withAgents || flows.Count == 0)
            return new AgentRunNames(flows, None._agents);

        var known = flows.Keys.ToList();
        var agents = await db.AgentSteps.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(step => step.OrgId == orgId && known.Contains(step.RunId) && step.Kind == AgentStepKind.Agent && step.AgentName != null && step.AgentName != string.Empty)
            .Select(step => new AgentLine(step.RunId, step.Number, step.StartedAt, step.CompletedAt, step.AgentName!))
            .ToListAsync(ct);
        return new AgentRunNames(flows, agents.ToLookup(line => line.RunId));
    }

    public string? FlowOf(Guid? runId) => runId is { } id ? _flows.GetValueOrDefault(id) : null;

    // The line of a step starts before its action and ends after it: the agent at work when something was written is the one whose line was under way then.
    // What a script or a check of the same run writes once the agent has ended is the flow's, like what a flow without agents writes.
    public string? AgentAt(Guid? runId, DateTime moment) =>
        FlowOf(runId) is { } flow
            ? _agents[runId!.Value].Where(line => line.WasUnderWayAt(moment)).MaxBy(line => (line.StartedAt, line.Number))?.Name ?? flow
            : null;

    private sealed record AgentLine(Guid RunId, int Number, DateTime StartedAt, DateTime? EndedAt, string Name)
    {
        public bool WasUnderWayAt(DateTime moment) => StartedAt <= moment && (EndedAt is not { } ended || ended >= moment);
    }
}
