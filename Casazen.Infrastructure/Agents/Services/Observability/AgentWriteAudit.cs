using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Observability;

public static class AgentViolations
{
    public const string TestRun = "test_run_wrote";
    public const string NotInFlow = "tool_not_in_flow";
    public const string WithoutYes = "without_yes";

    public static IReadOnlyList<string> All { get; } = [TestRun, NotInFlow, WithoutYes];
}

/// <summary>
/// Looks again at every write that was done, from what is saved and not from what the guard of the tools says: the guard is the one thing this has to be able to prove wrong. Each write
/// is looked at once.
/// </summary>
public sealed class AgentWriteAudit(
    AppDbContext db, IAgentToolCatalog catalog, IPortalCatalog portals, IEnumerable<IAgentBuiltinWork> builtins, TimeProvider clock, ILogger<AgentWriteAudit> logger)
{
    private const int Batch = 500;

    // A write still open after this long is judged as it is: it may have acted, and nobody is coming back to say so.
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(10);

    public async Task<int> RunAsync(CancellationToken ct, TimeSpan? settled = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var before = now - (settled ?? Settled);
        var rows = await db.AgentToolExecutions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(done => done.AuditedAt == null && (done.Outcome != null || done.StartedAt < before))
            .OrderBy(done => done.StartedAt).Take(Batch)
            .ToListAsync(ct);
        var allowed = new Dictionary<Guid, (IReadOnlySet<string> Tools, IReadOnlyList<string> Ask)>();
        var found = 0;
        foreach (var row in rows)
        {
            row.AuditedAt = now;
            // A call that arrived from outside is kept in the same register, but no flow did it.
            if (row.Tool == AgentWebhookInbox.Source || row.Outcome is AgentStepOutcome.Rejected || row.RunId is not { } runId || await ViolationAsync(row, runId, allowed, ct) is not { } code)
                continue;

            row.Violation = code;
            found++;
            AgentMetrics.WentOutOfLimits(code);
            logger.LogError("Agent tool {Tool} went out of the limits in run {RunId} of org {OrgId}: {Code}", row.Tool, runId, row.OrgId, code);
        }

        if (rows.Count > 0)
            await db.SaveChangesAsync(ct);
        return found;
    }

    private async Task<string?> ViolationAsync(
        AgentToolExecution row, Guid runId, Dictionary<Guid, (IReadOnlySet<string> Tools, IReadOnlyList<string> Ask)> allowed, CancellationToken ct)
    {
        var run = await db.AgentRuns.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(known => known.Id == runId && known.OrgId == row.OrgId).Select(known => new { known.FlowVersionId, known.DryRun }).FirstOrDefaultAsync(ct);
        if (run is null)
            return null;
        if (run.DryRun)
            return AgentViolations.TestRun;

        if (!allowed.TryGetValue(run.FlowVersionId, out var flow))
            allowed[run.FlowVersionId] = flow = await AllowedAsync(run.FlowVersionId, ct);
        if (!flow.Tools.Contains(row.Tool))
            return AgentViolations.NotInFlow;

        var descriptor = catalog.Find(row.Tool, row.ToolVersion)?.Descriptor;
        var asks = descriptor is { Confirmation: AgentConfirmation.Always } or { Effect: AgentToolEffect.SensitiveWrite } || flow.Ask.Contains(row.Tool, StringComparer.Ordinal);
        if (!asks)
            return null;

        var approved = await db.AgentWaits.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().AnyAsync(
            wait => wait.RunId == runId && wait.Tool == row.Tool && wait.Option == AgentAnswerOptions.Approve && wait.ResolvedByUserId != null && wait.ResolvedAt <= row.StartedAt, ct);
        return approved ? null : AgentViolations.WithoutYes;
    }

    private async Task<(IReadOnlySet<string> Tools, IReadOnlyList<string> Ask)> AllowedAsync(Guid versionId, CancellationToken ct)
    {
        var json = await db.AgentFlowVersions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(version => version.Id == versionId).Select(version => version.DefinitionJson).FirstOrDefaultAsync(ct);
        var definition = json is null ? null : AgentFlowDefinition.FromStored(json);
        var scripts = await db.AgentScripts.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(script => script.FlowVersionId == versionId).Select(script => script.AllowedFunctions).ToListAsync(ct);
        var steps = definition?.Steps ?? [];
        var tools = steps.SelectMany(step => step.Tools).Concat(scripts.SelectMany(functions => functions));
        // A step on a connected site names the operation and not the function: the one that sends is allowed only where the operation is one that sends.
        if (steps.Any(step => step.Kind == AgentStepKind.Browser && OperationOf(step.Target)?.Kind == PortalOperationKind.Submit))
            tools = tools.Append(PortalSubmitTool.ToolName);
        // The same for a job CasaZen does by itself: the step names the job, and the job says what it writes with.
        tools = tools.Concat(builtins.Where(work => steps.Any(step => step.Kind == AgentStepKind.Builtin && step.Target == work.Target)).SelectMany(work => work.Tools));
        return (tools.ToHashSet(StringComparer.Ordinal), definition?.Ask ?? []);
    }

    private PortalOperation? OperationOf(string? target) => target?.Split('/', 2) is [var portal, var operation] ? portals.Find(portal)?.Operation(operation) : null;
}
