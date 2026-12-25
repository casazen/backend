using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>
/// The counts of the staff page and of the alerts, on every organization. The medians and the percentiles need the words of PostgreSQL; the
/// fragments put together here are constants of this file, and every value is a parameter.
/// </summary>
public sealed class AgentHealthQueries(AppDbContext db)
{
    private const string FailedRun = """(r."Status" = 'Failed' OR (r."Status" = 'HandedOver' AND r."StatusCode" = ANY({2})))""";

    private const string RunCounts =
        $"""
         count(*)::int AS "Runs",
         (count(*) FILTER (WHERE r."Status" = 'Done' AND NOT r."WithPerson"))::int AS "Alone",
         (count(*) FILTER (WHERE (r."Status" = 'Done' AND r."WithPerson") OR (r."Status" = 'HandedOver' AND NOT {FailedRun})))::int AS "WithPerson",
         (count(*) FILTER (WHERE {FailedRun}))::int AS "Failed",
         (count(*) FILTER (WHERE r."EndedAt" IS NULL))::int AS "Running",
         coalesce(sum(r."TokensUsed"), 0)::bigint AS "Tokens",
         coalesce(sum(r."AiDecisions"), 0)::int AS "AiDecisions",
         percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM r."EndedAt" - r."StartedAt")::double precision / 60) AS "MedianMinutes"
         """;

    private const string RunsInWindow = """FROM "AgentRuns" r WHERE r."StartedAt" >= {0} AND r."StartedAt" < {1}""";

    private const string Totals = $"""SELECT '' AS "Specialist", {RunCounts} {RunsInWindow}""";

    private const string BySpecialist =
        $"""
         SELECT coalesce(r."Specialist", 'coordinator') AS "Specialist", {RunCounts} {RunsInWindow}
         GROUP BY coalesce(r."Specialist", 'coordinator') ORDER BY count(*) DESC
         """;

    private const string ByVersion =
        $"""
         SELECT r."FlowVersionNumber" AS "Number", {RunCounts}
         FROM "AgentRuns" r WHERE r."FlowId" = {"{0}"} AND r."StartedAt" >= {"{1}"} GROUP BY r."FlowVersionNumber"
         """;

    private const string Durations =
        """
        (percentile_cont(0.5) WITHIN GROUP (ORDER BY c."DurationMs"))::int AS "MedianMs",
        (percentile_cont(0.95) WITHIN GROUP (ORDER BY c."DurationMs"))::int AS "P95Ms"
        """;

    private const string CallsInWindow = """FROM "AgentCalls" c WHERE c."Kind" = {2} AND c."At" >= {0} AND c."At" < {1}""";

    private const string ByTool =
        $"""
         SELECT coalesce(c."Tool", 'unknown') AS "Tool", count(*)::int AS "Calls", (count(*) FILTER (WHERE c."Outcome" = 'Failed'))::int AS "Failures", {Durations} {CallsInWindow}
         GROUP BY coalesce(c."Tool", 'unknown') ORDER BY count(*) FILTER (WHERE c."Outcome" = 'Failed') DESC, count(*) DESC, 1 LIMIT 10
         """;

    private const string ByModel =
        $"""
         SELECT coalesce(c."Provider", 'unknown') AS "Provider", coalesce(c."Model", 'unknown') AS "Model", count(*)::int AS "Calls", coalesce(sum(c."Tokens"), 0)::bigint AS "Tokens",
         (count(*) FILTER (WHERE c."Outcome" = 'Failed'))::int AS "Errors", {Durations} {CallsInWindow}
         GROUP BY 1, 2 ORDER BY count(*) DESC, 1, 2
         """;

    private static readonly string[] TechnicalCodes = [.. AgentRunResults.TechnicalCodes];

    public sealed record RunRow(string Specialist, int Runs, int Alone, int WithPerson, int Failed, int Running, long Tokens, int AiDecisions, double? MedianMinutes);

    public sealed record VersionRow(int Number, int Runs, int Alone, int WithPerson, int Failed, int Running, long Tokens, int AiDecisions, double? MedianMinutes);

    public sealed record ToolRow(string Tool, int Calls, int Failures, int? MedianMs, int? P95Ms);

    public sealed record ModelRow(string Provider, string Model, int Calls, long Tokens, int Errors, int? MedianMs, int? P95Ms);

    public async Task<RunRow> TotalsAsync(DateTime from, DateTime to, CancellationToken ct) =>
        (await db.Database.SqlQueryRaw<RunRow>(Totals, from, to, TechnicalCodes).ToListAsync(ct)).Single();

    public async Task<List<RunRow>> BySpecialistAsync(DateTime from, DateTime to, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<RunRow>(BySpecialist, from, to, TechnicalCodes).ToListAsync(ct);

    public async Task<List<VersionRow>> ByVersionAsync(Guid flowId, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<VersionRow>(ByVersion, flowId, DateTime.UnixEpoch, TechnicalCodes).ToListAsync(ct);

    public async Task<List<ToolRow>> ByToolAsync(DateTime from, DateTime to, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<ToolRow>(ByTool, from, to, nameof(AgentCallKind.Tool)).ToListAsync(ct);

    public async Task<List<ModelRow>> ByModelAsync(DateTime from, DateTime to, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<ModelRow>(ByModel, from, to, nameof(AgentCallKind.Model)).ToListAsync(ct);

    public IQueryable<AgentRun> Runs => db.AgentRuns.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking();

    public IQueryable<AgentCall> Calls(DateTime from) => db.AgentCalls.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().Where(call => call.At >= from);

    public IQueryable<AgentToolExecution> Violations(DateTime from) =>
        db.AgentToolExecutions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().Where(done => done.Violation != null && done.StartedAt >= from);

    /// <summary>Late on its own next step, or on the hour of its wait. A run that waits for a person is not stuck, and neither is one whose flow was paused.</summary>
    public IQueryable<AgentRun> Stuck(DateTime late)
    {
        var waits = db.AgentWaits.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking();
        return Runs.Where(run =>
            (run.Status == AgentRunStatus.Running && run.NextStepAt < late)
            || ((run.Status == AgentRunStatus.Waiting || run.Status == AgentRunStatus.WaitingPerson)
                && waits.Any(wait => wait.RunId == run.Id && wait.ResolvedAt == null && (wait.WakeAt < late || wait.Deadline < late))));
    }
}
