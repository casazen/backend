using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Updates;

/// <summary>
/// Compares the functions a flow was written with and those of today. The decision about one version of a flow and one state of the catalog is a row of
/// <see cref="AgentToolExecution"/>: it is taken once, so a version the person went back to is not changed again behind them.
/// </summary>
public sealed class AgentFlowUpdater(
    AppDbContext db,
    IAgentToolCatalog catalog,
    AgentFlowTransformations transformations,
    IAgentFlowAdapter adapter,
    IAgentFlowService flows,
    IAgentTrialService trials,
    AgentUpdateNotices notices,
    IAgentNoticePublisher publisher,
    IAgentAccess access,
    AgentUpkeepBudget budget,
    IFeatureFlags featureFlags,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<AgentFlowUpdater> logger) : IAgentFlowUpdater
{
    public const string Source = "flow.update";

    // While a release goes out two versions of CasaZen run together, and the older one does not know the functions of the newer: a flow just written is not judged yet.
    public static readonly TimeSpan ReleaseTime = TimeSpan.FromHours(1);

    // The trials cost, and nobody uses these flows: they wait until somebody turns them on. A function that is gone does not let anybody do that, so those are brought up to date all the same.
    private static readonly AgentFlowStatus[] Resting = [AgentFlowStatus.Draft, AgentFlowStatus.Paused];

    public async Task<IReadOnlyList<AgentFlowReference>> BehindAsync(CancellationToken ct)
    {
        var used = await db.AgentFlowDependencies.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Select(dependency => new { dependency.FunctionName, dependency.FunctionVersion }).Distinct().ToListAsync(ct);
        var behind = new HashSet<AgentFlowReference>();
        foreach (var function in used)
        {
            if (ChangeOf(function.FunctionName, function.FunctionVersion) is not { } change)
                continue;

            var flowsOf = await db.AgentFlowDependencies.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
                .Where(dependency => dependency.FunctionName == function.FunctionName && dependency.FunctionVersion == function.FunctionVersion)
                .Join(db.AgentFlowVersions, dependency => dependency.FlowVersionId, version => version.Id, (_, version) => new { version.FlowId, version.Number })
                .Join(db.AgentFlows.Where(flow => flow.DeletedAt == null), version => version.FlowId, flow => flow.Id, (version, flow) => new { flow.OrgId, flow.Id, flow.Status, flow.ActiveVersion, version.Number })
                .Where(row => row.ActiveVersion == row.Number)
                .Select(row => new { row.OrgId, row.Id, row.Status })
                .ToListAsync(ct);
            if (flowsOf.Count > 0)
                logger.LogInformation("Agent tool {Tool} version {Version} is still used by {Flows} flows: it has to stay in the catalog", function.FunctionName, function.FunctionVersion, flowsOf.Count);
            behind.UnionWith(flowsOf.Where(flow => !change.StillThere || !Resting.Contains(flow.Status)).Select(flow => new AgentFlowReference(flow.OrgId, flow.Id)));
        }

        var codes = AgentFlowUpdateReasons.Stops.ToList();
        var stopped = await db.AgentFlows.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(flow => flow.DeletedAt == null && flow.Status == AgentFlowStatus.NeedsAttention && codes.Contains(flow.AttentionCode!))
            .Select(flow => new { flow.OrgId, flow.Id }).ToListAsync(ct);
        behind.UnionWith(stopped.Select(flow => new AgentFlowReference(flow.OrgId, flow.Id)));
        return [.. behind];
    }

    public async Task<AgentFlowUpdateResult> UpdateAsync(Guid orgId, Guid flowId, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentFlowUpdates) || !await CommercialModuleAccess.HasAsync(db, orgId, CommercialAddon.Ai, configuration, ct))
            return AgentFlowUpdateResult.NotAvailable;

        await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db, PostgresAdvisoryLocks.Scope.AgentFlowUpdate, flowId.ToString("N"), ct);
        if (turn is null)
            return AgentFlowUpdateResult.Later;

        var flow = await db.AgentFlows.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == flowId && row.DeletedAt == null, ct);
        var version = flow is null ? null : await db.AgentFlowVersions.AsNoTracking().FirstOrDefaultAsync(row => row.FlowId == flow.Id && row.Number == flow.ActiveVersion, ct);
        if (flow is null || version is null || AgentFlowDefinition.FromStored(version.DefinitionJson) is not { } definition)
            return AgentFlowUpdateResult.NotAvailable;

        // The engine gives the flow of somebody who left to an administrator: the update waits for them.
        if (!await access.CanAsync(orgId, flow.OwnerUserId, HostPermissions.AgentsWrite, null, ct))
            return AgentFlowUpdateResult.NotAvailable;

        var pins = await AgentFunctionPins.OfAsync(db, orgId, version.Id, ct);
        var changes = pins.OrderBy(function => function.Key, StringComparer.Ordinal).Select(function => ChangeOf(function.Key, function.Value)).OfType<AgentFunctionChange>().ToList();
        if (changes.Count == 0)
        {
            await ResumeAsync(flow, ct);
            return AgentFlowUpdateResult.UpToDate;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (changes.Any(change => !change.StillThere) && version.CreatedAt > now - ReleaseTime)
            return AgentFlowUpdateResult.Later;

        var scripts = await db.AgentScripts.AsNoTracking().Where(script => script.OrgId == orgId && script.FlowVersionId == version.Id).ToListAsync(ct);
        var update = new Update(
            flow, version,
            new AgentFlowContent(definition, [.. scripts.Select(script => new AgentScriptDraft(script.StepKey, script.Code, script.Explanation, script.AllowedFunctions))]),
            pins, changes, KeyOf(version, changes), now);
        if (await db.AgentToolExecutions.AsNoTracking().AnyAsync(row => row.OrgId == orgId && row.Key == update.Key, ct))
            return AgentFlowUpdateResult.UpToDate;
        if (!await budget.HasRoomAsync(orgId, ct))
            return AgentFlowUpdateResult.Later;

        return await UpdateAsync(update, ct);
    }

    private async Task<AgentFlowUpdateResult> UpdateAsync(Update update, CancellationToken ct)
    {
        var (candidate, ended) = await PrepareAsync(update, ct);
        if (candidate is null)
            return await EndAsync(update, ended, ct);

        AgentTrialEvidence after;
        AgentTrialEvidence? before = null;
        try
        {
            after = await TryAsync(update, candidate.Content, null, ct);
            if (EndOf(after) is { } stopped)
                return await EndAsync(update, stopped, ct);

            if (update.Works && (candidate.InScripts || after.Trial.Cases.Any(AgentTrialComparison.IsBroken)))
            {
                before = await TryAsync(update, update.Content, update.Pins, ct);
                if (EndOf(before) is { } interrupted)
                    return await EndAsync(update, interrupted, ct);
            }
        }
        catch (DomainException ex)
        {
            logger.LogInformation("The next version of agent flow {FlowId} in org {OrgId} cannot be tried: {Code}", update.Flow.Id, update.Flow.OrgId, ex.Code);
            return await KeepAsync(update, ct);
        }

        var problems = AgentTrialComparison.Problems(before, after).ToList();
        if (candidate.InScripts && before is not null)
            problems.AddRange(AgentTrialComparison.Differences(before, after, candidate.Replacements, AgentSchemaWords.Defaults(update.Changes.Select(change => change.Latest).OfType<AgentToolDescriptor>())));

        problems.AddRange(AgentTrialComparison.Unproved(before, after, candidate.Rewritten));
        if (problems.Count > 0)
        {
            logger.LogInformation("The next version of agent flow {FlowId} in org {OrgId} is not certain: {Problems}", update.Flow.Id, update.Flow.OrgId, problems);
            return await KeepAsync(update, ct);
        }

        var moved = AgentFlowUpdateGuard.Differences(update.Content, candidate.Content, candidate.Replacements);
        return moved.Count > 0 || update.Changes.Any(change => change.NeedsConsent)
            ? await SaveAsync(update, candidate, turnOn: false, after.Trial.Cases.Count, ct)
            : await SaveAsync(update, candidate, turnOn: true, after.Trial.Cases.Count, ct);
    }

    private AgentFunctionChange? ChangeOf(string name, int version)
    {
        var used = catalog.Find(name, version)?.Descriptor;

        // The flow was written by a newer release than the one that is reading it.
        if (used is null && catalog.Find(name)?.Descriptor is { } known && known.Version < version)
            return null;

        var path = transformations.PathOf(name, version, catalog);
        var latest = catalog.Find(path.Function)?.Descriptor;
        return used is not null && path.Steps.Count == 0 && (latest is null || latest.Version == version) ? null : new AgentFunctionChange(name, version, used, latest);
    }

    private async Task<(Candidate? Candidate, AgentFlowAdaptationOutcome Ended)> PrepareAsync(Update update, CancellationToken ct)
    {
        var content = update.Content;
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        var gaps = new List<AgentFunctionChange>();
        foreach (var change in update.Changes)
        {
            var path = transformations.PathOf(change.Name, change.UsedVersion, catalog);
            if (change.Latest is null || path.HasHole)
                return (null, AgentFlowAdaptationOutcome.NotPossible);

            foreach (var step in path.Steps)
                content = step.Apply(content);
            if (path.Function != change.Name)
                replacements[change.Name] = path.Function;
            var gap = new AgentFunctionChange(path.Function, path.Version, catalog.Find(path.Function, path.Version)?.Descriptor, change.Latest);
            if (path.Version < change.Latest.Version && !gap.TakesTheSameCalls)
                gaps.Add(gap);
        }

        var broken = content.Scripts.Where(script => gaps.Any(gap => script.AllowedFunctions.Contains(gap.Name, StringComparer.Ordinal))).ToList();
        if (broken.Count == 0)
        {
            // The same call may now give another answer: whatever code reads it is compared, also when nobody had to touch it.
            var inScripts = update.Content.Scripts.Any(script => update.Changes.Any(change => script.AllowedFunctions.Contains(change.Name, StringComparer.Ordinal)));
            return (new Candidate(content, replacements, inScripts, []), default);
        }

        var called = gaps.Where(gap => broken.Any(script => script.AllowedFunctions.Contains(gap.Name, StringComparer.Ordinal))).ToList();
        var adaptation = await adapter.AdaptAsync(new AgentFlowAdaptationRequest(update.Flow.OrgId, broken, called), ct);
        if (adaptation.Outcome != AgentFlowAdaptationOutcome.Adapted)
            return (null, adaptation.Outcome);

        var written = adaptation.Scripts.ToDictionary(script => script.StepKey, StringComparer.Ordinal);
        content = content with { Scripts = [.. content.Scripts.Select(script => written.GetValueOrDefault(script.StepKey, script))] };
        return (new Candidate(content, replacements, InScripts: true, [.. written.Keys]), default);
    }

    private async Task<AgentTrialEvidence> TryAsync(Update update, AgentFlowContent content, IReadOnlyDictionary<string, int>? versions, CancellationToken ct)
    {
        var recorder = new AgentTrialRecorder();
        var trial = await trials.TryDraftAsync(
            update.Flow.OrgId, update.Flow.OwnerUserId,
            new AgentTrialDraft(update.Flow.Name, content.Definition, content.Scripts, update.Flow.Id) { ToolVersions = versions, TokenPurpose = AgentTokenPurposes.Updates, At = update.Now, Recorder = recorder },
            ct);
        return new AgentTrialEvidence(trial, recorder.Writes, recorder.Runs);
    }

    private static AgentFlowAdaptationOutcome? EndOf(AgentTrialEvidence evidence) =>
        evidence.Trial.Cases.Any(tried => tried.ReasonCode == AgentReasons.AiOutOfCredit) ? AgentFlowAdaptationOutcome.OutOfCredit
        : evidence.Trial.Cases.Any(tried => tried.ReasonCode == AgentReasons.AiUnavailable) ? AgentFlowAdaptationOutcome.Unavailable
        : null;

    private Task<AgentFlowUpdateResult> EndAsync(Update update, AgentFlowAdaptationOutcome outcome, CancellationToken ct) => outcome switch
    {
        AgentFlowAdaptationOutcome.OutOfCredit => WaitCreditAsync(update, ct),
        AgentFlowAdaptationOutcome.Unavailable => Task.FromResult(AgentFlowUpdateResult.Later),
        _ => KeepAsync(update, ct),
    };

    private async Task<AgentFlowUpdateResult> SaveAsync(Update update, Candidate candidate, bool turnOn, int cases, CancellationToken ct)
    {
        var flow = update.Flow;
        AgentFlowNotice notice;
        try
        {
            notice = await StoreAsync(update, candidate, turnOn, cases, ct);
        }
        catch (DomainConflictException ex) when (ex.Code == "flow_version_conflict")
        {
            // The person changed the flow in the meantime: the next round starts from what they wrote.
            return AgentFlowUpdateResult.Later;
        }
        catch (DomainException ex)
        {
            logger.LogWarning("The next version of agent flow {FlowId} in org {OrgId} was refused: {Code}", flow.Id, flow.OrgId, ex.Code);
            return await KeepAsync(update, ct);
        }

        logger.LogInformation(
            "Agent flow {FlowId} of org {OrgId} has a new version after the release of {Functions}, tried on {Cases} cases: {State}",
            flow.Id, flow.OrgId, update.Changes.Select(change => change.Name), cases, turnOn ? "on" : "waits for the person");
        if (turnOn)
            await ResumeAsync(flow, ct);
        await publisher.PublishAsync(notice.UserId, notice.Id, ct);
        return turnOn ? AgentFlowUpdateResult.Applied : AgentFlowUpdateResult.Offered;
    }

    // The version, what the person reads about it and the decision not to do it again are there together, or not at all.
    private async Task<AgentFlowNotice> StoreAsync(Update update, Candidate candidate, bool turnOn, int cases, CancellationToken ct)
    {
        var (flow, version) = (update.Flow, update.Version);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var draft = new AgentVersionDraft(
            candidate.Content.Definition, AgentFlowUpdateReasons.Version, version.Number, candidate.Rewritten.Count > 0 ? AgentVersionAuthor.Builder : AgentVersionAuthor.System, candidate.Content.Scripts);
        var next = (await flows.AddVersionAsync(flow.OrgId, flow.OwnerUserId, flow.Id, draft, ct)).Version.Number;
        if (!turnOn && update.Works)
            await flows.RestoreAsync(flow.OrgId, flow.OwnerUserId, flow.Id, version.Number, ct);
        else if (!turnOn)
            await StopAsync(flow, version.Number, AgentFlowUpdateReasons.NeedsConsent, ct);

        await notices.CloseAsync(flow, ct);
        var notice = notices.Add(
            flow,
            new AgentUpdateNews(turnOn ? AgentFlowNoticeStatus.Applied : AgentFlowNoticeStatus.Available, version.Number, next, update.Content.Definition, update.Changes, cases, Stopped: !update.Works));
        Decide(update, turnOn ? AgentStepOutcome.Ok : AgentStepOutcome.NeedsConfirmation, turnOn ? AgentFlowUpdateReasons.Updated : AgentFlowUpdateReasons.NeedsConsent);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return notice;
    }

    private async Task<AgentFlowUpdateResult> KeepAsync(Update update, CancellationToken ct)
    {
        var (flow, version) = (update.Flow, update.Version);
        db.ChangeTracker.Clear();
        if (!update.Works)
            await StopAsync(flow, version.Number, AgentFlowUpdateReasons.NotCertain, ct);
        var notice = notices.Add(
            flow, new AgentUpdateNews(update.Works ? AgentFlowNoticeStatus.Kept : AgentFlowNoticeStatus.Stopped, version.Number, version.Number, update.Content.Definition, update.Changes));
        Decide(update, AgentStepOutcome.Rejected, AgentFlowUpdateReasons.NotCertain);
        await db.SaveChangesAsync(ct);
        await publisher.PublishAsync(notice.UserId, notice.Id, ct);
        return AgentFlowUpdateResult.Kept;
    }

    // Nothing is decided: the flow goes on while it can, and the next round asks again.
    private async Task<AgentFlowUpdateResult> WaitCreditAsync(Update update, CancellationToken ct)
    {
        var (flow, version) = (update.Flow, update.Version);
        if (update.Works)
            return AgentFlowUpdateResult.WaitingCredit;

        db.ChangeTracker.Clear();
        var told = await db.AgentFlowNotices.AsNoTracking()
            .AnyAsync(row => row.OrgId == flow.OrgId && row.FlowId == flow.Id && row.FromVersion == version.Number && row.Status == AgentFlowNoticeStatus.WaitingCredit, ct);
        await StopAsync(flow, version.Number, AgentFlowUpdateReasons.OutOfCredit, ct);
        var notice = told ? null : notices.Add(flow, new AgentUpdateNews(AgentFlowNoticeStatus.WaitingCredit, version.Number, version.Number, update.Content.Definition, update.Changes));
        await db.SaveChangesAsync(ct);
        if (notice is not null)
            await publisher.PublishAsync(notice.UserId, notice.Id, ct);
        return AgentFlowUpdateResult.WaitingCredit;
    }

    private async Task StopAsync(AgentFlow flow, int activeVersion, string code, CancellationToken ct)
    {
        var row = await db.AgentFlows.FirstAsync(row => row.OrgId == flow.OrgId && row.Id == flow.Id, ct);
        row.ActiveVersion = activeVersion;
        row.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        if (row.Status != AgentFlowStatus.Active)
            return;

        row.Status = AgentFlowStatus.NeedsAttention;
        row.AttentionCode = code;
    }

    // Only a flow an update has stopped: what a person paused stays paused.
    private async Task ResumeAsync(AgentFlow flow, CancellationToken ct)
    {
        if (flow is not { Status: AgentFlowStatus.NeedsAttention, AttentionCode: { } code } || !AgentFlowUpdateReasons.Stops.Contains(code))
            return;

        try
        {
            await flows.ActivateAsync(flow.OrgId, flow.OwnerUserId, flow.Id, ct);
            await notices.CloseAsync(flow, ct);
        }
        catch (DomainException ex)
        {
            logger.LogWarning("Agent flow {FlowId} of org {OrgId} is up to date and cannot start again: {Code}", flow.Id, flow.OrgId, ex.Code);
        }
    }

    private void Decide(Update update, AgentStepOutcome outcome, string reason) => db.AgentToolExecutions.Add(new AgentToolExecution
    {
        OrgId = update.Flow.OrgId,
        Key = update.Key,
        UserId = update.Flow.OwnerUserId,
        Tool = Source,
        ToolVersion = update.Version.Number,
        InputHash = update.Key[^AgentToolExecution.HashLength..],
        Outcome = outcome,
        ReasonCode = reason,
        StartedAt = update.Now,
        CompletedAt = clock.GetUtcNow().UtcDateTime,
    });

    private static string KeyOf(AgentFlowVersion version, IReadOnlyList<AgentFunctionChange> changes)
    {
        var state = string.Join('\n', changes.Select(change => string.Create(
            CultureInfo.InvariantCulture, $"{change.Name}@{change.UsedVersion}:{change.StillThere}>{change.Latest?.Name}@{change.Latest?.Version}")));
        return $"{Source}:{version.Id:N}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state)))}";
    }

    private sealed record Update(
        AgentFlow Flow, AgentFlowVersion Version, AgentFlowContent Content, IReadOnlyDictionary<string, int> Pins, IReadOnlyList<AgentFunctionChange> Changes, string Key, DateTime Now)
    {
        public bool Works => Changes.All(change => change.StillThere);
    }

    /// <param name="InScripts">Code calls what has changed, also when nobody had to touch it.</param>
    /// <param name="Rewritten">The steps whose code was written again by the AI.</param>
    private sealed record Candidate(AgentFlowContent Content, IReadOnlyDictionary<string, string> Replacements, bool InScripts, IReadOnlyList<string> Rewritten);
}
