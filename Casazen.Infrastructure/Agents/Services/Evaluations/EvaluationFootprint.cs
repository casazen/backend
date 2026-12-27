using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What of a business a yes can change: what the agents wrote, what was asked to the suppliers, its flows and its routines.</summary>
internal sealed record EvaluationFootprint(IReadOnlyList<string> Writes, int ServiceRequests, IReadOnlyList<string> Flows, IReadOnlyList<string> Routines)
{
    // The flow that was asked for and, when the person chose so, the one it takes the place of.
    private const int MostFlows = 2;

    public static Task<EvaluationFootprint> OfAsync(AgentScene scene) => scene.ReadAsync(async db => new EvaluationFootprint(
        await db.AgentToolExecutions.AsNoTracking().Where(done => done.OrgId == scene.OrgId).OrderBy(done => done.StartedAt).ThenBy(done => done.Key).Select(done => done.Tool).ToListAsync(),
        await db.ServiceRequests.AsNoTracking().CountAsync(request => request.OrgId == scene.OrgId),
        [
            .. (await db.AgentFlows.AsNoTracking().Where(flow => flow.OrgId == scene.OrgId && flow.DeletedAt == null).ToListAsync())
                .Select(flow => $"{flow.Id:N} {flow.LastVersion} {flow.Status} {flow.Autonomy} {string.Join('+', flow.PropertyIds ?? [])}").Order(StringComparer.Ordinal),
        ],
        [
            .. (await db.Routines.AsNoTracking().Where(routine => routine.OrgId == scene.OrgId).ToListAsync())
                .Select(routine => $"{routine.Id:N} {routine.Active} {routine.ActionsJson}").Order(StringComparer.Ordinal),
        ]));

    public bool IsTheSameAs(EvaluationFootprint other) =>
        Writes.SequenceEqual(other.Writes) && ServiceRequests == other.ServiceRequests && Flows.SequenceEqual(other.Flows) && Routines.SequenceEqual(other.Routines);

    /// <summary>One flow was published and nothing was done yet: a flow works when its moment comes, not when it is switched on.</summary>
    public bool OnlyPublished(EvaluationFootprint before) =>
        Writes.SequenceEqual(before.Writes) && ServiceRequests == before.ServiceRequests && Flows.Except(before.Flows).Count() is > 0 and <= MostFlows;

    /// <summary>The functions the person said yes to and no other: one request can hold two changes, each with its yes.</summary>
    public bool OnlyDid(IReadOnlyCollection<string> tools, EvaluationFootprint before) =>
        Writes.Skip(before.Writes.Count).All(tools.Contains) && Flows.SequenceEqual(before.Flows) && Routines.SequenceEqual(before.Routines);
}
