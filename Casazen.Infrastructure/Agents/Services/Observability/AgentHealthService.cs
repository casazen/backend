using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Observability;

public sealed class AgentHealthService(
    AppDbContext db, AgentHealthQueries queries, AgentServiceHealthReader services, IOptions<AgentObservabilityOptions> options, TimeProvider clock) : IAgentHealthService
{
    public const int MaxPageSize = 100;

    private const int MaxReasons = 10;

    public async Task<AgentHealth> GetAsync(AgentHealthPeriod period, CancellationToken ct)
    {
        var now = Now;
        var length = LengthOf(period);
        var from = now - length;
        var totals = await queries.TotalsAsync(from, now, ct);
        var previous = await queries.TotalsAsync(from - length, from, ct);
        var specialists = await queries.BySpecialistAsync(from, now, ct);
        var tools = await queries.ByToolAsync(from, now, ct);
        var models = await queries.ByModelAsync(from, now, ct);

        return new AgentHealth(
            period,
            now,
            TotalsOf(totals, await StuckAsync(ct)),
            TotalsOf(previous, stuck: 0),
            await ReasonsAsync(from, ct),
            [.. tools.Select(tool => new AgentToolHealth(tool.Tool, tool.Calls, tool.Failures, tool.MedianMs, tool.P95Ms))],
            [.. specialists.Select(row => new AgentSpecialistHealth(row.Specialist, row.Runs, row.Alone, row.WithPerson, row.Failed, row.Tokens / row.Runs, Rounded(row.MedianMinutes)))],
            [.. models.Select(model => new AgentModelHealth(model.Provider, model.Model, model.Calls, model.Tokens, model.Errors, model.MedianMs, model.P95Ms))],
            await GuardrailsAsync(from, ct),
            await services.ReadAsync(ct),
            await db.AgentAlerts.AsNoTracking().Where(alert => alert.ClosedAt == null).OrderBy(alert => alert.OpenedAt)
                .Select(alert => new AgentAlertView(alert.Id, alert.Kind, alert.OpenedAt, alert.LastAt, alert.Count)).ToListAsync(ct));
    }

    public async Task<AgentHealthRuns> RunsAsync(AgentRunSelection? selection, AgentHealthPeriod period, int page, int pageSize, CancellationToken ct)
    {
        var now = Now;
        var from = now - LengthOf(period);
        var codes = AgentRunResults.TechnicalCodes;
        var runs = selection == AgentRunSelection.Stuck
            ? queries.Stuck(LateAt(now))
            : queries.Runs.Where(run => run.StartedAt >= from);
        runs = selection switch
        {
            AgentRunSelection.Failed => runs.Where(run => run.Status == AgentRunStatus.Failed || (run.Status == AgentRunStatus.HandedOver && codes.Contains(run.StatusCode!))),
            AgentRunSelection.WithPerson => runs.Where(run =>
                (run.Status == AgentRunStatus.Done && run.WithPerson) || (run.Status == AgentRunStatus.HandedOver && !codes.Contains(run.StatusCode!))),
            _ => runs,
        };

        var total = await runs.CountAsync(ct);
        var size = Math.Clamp(pageSize, 1, MaxPageSize);
        var rows = await runs
            .OrderByDescending(run => run.StartedAt).ThenBy(run => run.Id)
            .Skip((Math.Max(page, 1) - 1) * size).Take(size)
            .Join(db.Orgs, run => run.OrgId, org => org.Id, (run, org) => new
            {
                run.Id,
                run.OrgId,
                org.Name,
                run.FlowId,
                run.FlowVersionNumber,
                run.Specialist,
                run.Status,
                run.StatusCode,
                run.StartedAt,
                run.EndedAt,
                run.TokensUsed,
                run.TraceParent,
            })
            .OrderByDescending(run => run.StartedAt).ThenBy(run => run.Id)
            .ToListAsync(ct);
        return new AgentHealthRuns(
            [
                .. rows.Select(run =>
                {
                    var traceId = AgentTelemetry.TraceIdOf(run.TraceParent);
                    return new AgentHealthRun(
                        run.Id, run.OrgId, run.Name, run.FlowId, run.FlowVersionNumber, run.Specialist, run.Status, run.StatusCode, run.StartedAt, run.EndedAt, run.TokensUsed,
                        traceId, options.Value.UrlOf(traceId));
                }),
            ],
            total);
    }

    public async Task<IReadOnlyList<AgentVersionHealth>?> VersionsAsync(Guid flowId, CancellationToken ct)
    {
        var active = await db.AgentFlows.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(flow => flow.Id == flowId).Select(flow => (int?)flow.ActiveVersion).FirstOrDefaultAsync(ct);
        if (active is null)
            return null;

        var versions = await db.AgentFlowVersions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(version => version.FlowId == flowId).OrderByDescending(version => version.Number)
            .Select(version => new { version.Number, version.CreatedAt }).ToListAsync(ct);
        var runs = (await queries.ByVersionAsync(flowId, ct)).ToDictionary(row => row.Number);
        return
        [
            .. versions.Select(version => runs.GetValueOrDefault(version.Number) is { } row
                ? new AgentVersionHealth(
                    version.Number, version.Number == active, row.Runs, row.Alone, row.WithPerson, row.Failed, row.Tokens / row.Runs, Rounded(row.MedianMinutes), version.CreatedAt)
                : new AgentVersionHealth(version.Number, version.Number == active, 0, 0, 0, 0, 0, null, version.CreatedAt)),
        ];
    }

    public async Task<int> StuckAsync(CancellationToken ct) => await queries.Stuck(LateAt(Now)).CountAsync(ct);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private DateTime LateAt(DateTime now) => now.AddMinutes(-options.Value.StuckMinutes);

    private static TimeSpan LengthOf(AgentHealthPeriod period) => period switch
    {
        AgentHealthPeriod.Day => TimeSpan.FromDays(1),
        AgentHealthPeriod.Week => TimeSpan.FromDays(7),
        _ => TimeSpan.FromDays(30),
    };

    private static AgentHealthTotals TotalsOf(AgentHealthQueries.RunRow row, int stuck) =>
        new(row.Runs, row.Alone, row.WithPerson, row.Failed, stuck, row.Running, row.Tokens, row.AiDecisions, Rounded(row.MedianMinutes));

    private static double? Rounded(double? minutes) => minutes is { } value ? Math.Round(value, 1) : null;

    private async Task<IReadOnlyList<AgentReasonCount>> ReasonsAsync(DateTime from, CancellationToken ct) =>
        [
            .. (await queries.Runs
                .Where(run => run.StartedAt >= from && run.StatusCode != null && (run.Status == AgentRunStatus.Failed || run.Status == AgentRunStatus.HandedOver))
                .GroupBy(run => run.StatusCode!)
                .Select(group => new { Code = group.Key, Count = group.Count() })
                .OrderByDescending(reason => reason.Count).ThenBy(reason => reason.Code)
                .Take(MaxReasons)
                .ToListAsync(ct)).Select(reason => new AgentReasonCount(reason.Code, reason.Count)),
        ];

    private async Task<AgentGuardrailCounts> GuardrailsAsync(DateTime from, CancellationToken ct)
    {
        var refused = (await queries.Calls(from)
            .Where(call => call.ReasonCode != null && call.Outcome != AgentStepOutcome.Ok)
            .GroupBy(call => new { call.Kind, call.ReasonCode })
            .Select(group => new { group.Key.Kind, Code = group.Key.ReasonCode!, Count = group.Count() })
            .ToListAsync(ct));

        int Of(AgentCallKind kind, params IEnumerable<string> codes) => refused.Where(call => call.Kind == kind && codes.Contains(call.Code)).Sum(call => call.Count);

        return new AgentGuardrailCounts(
            await queries.Violations(from).CountAsync(ct),
            Of(AgentCallKind.Tool, AgentRunResults.BlockedCodes),
            Of(AgentCallKind.Model, AgentRunResults.InvalidAnswerCodes),
            Of(AgentCallKind.Model, AgentModelReasons.UnknownTool) + Of(AgentCallKind.Tool, AgentReasons.ToolUnknown));
    }
}
