using System.Diagnostics;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// The only way a flow reaches a tool. Whatever asks (an agent, a script, a step) goes through the same doors, in this order: flag, tools of the step, input, permission and
/// houses, commercial module, confirmation, key against the doubles.
/// </summary>
public sealed class AgentToolRunner(
    AppDbContext db,
    IServiceScopeFactory scopes,
    IAgentToolCatalog catalog,
    IAgentAccess access,
    IAgentReachReader reaches,
    IFeatureFlags featureFlags,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<AgentToolRunner> logger,
    IAgentCallLog? calls = null) : IAgentToolRunner
{
    private readonly Dictionary<Guid, IReadOnlyList<string>> _askedByFlow = [];

    public async Task<AgentToolResult> RunAsync(string tool, AgentToolCall call, AgentExecutionLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(limits);

        var started = Stopwatch.GetTimestamp();
        using var span = AgentTelemetry.Start(AgentTelemetry.Tool);
        var result = await GuardAsync(tool, call, limits, ct);
        var elapsed = Stopwatch.GetElapsedTime(started);

        // Who asks is an AI or a script: a name nobody registered can hold anything, and it stops here.
        var name = catalog.All.Any(known => string.Equals(known.Name, tool, StringComparison.Ordinal)) ? tool : AgentTelemetry.Unknown;
        logger.LogInformation(
            "Agent tool {Tool} for run {RunId} of org {OrgId}: {Outcome} {ReasonCode}, dry run {DryRun}, {Elapsed} ms",
            name, call.RunId, call.OrgId, result.Outcome, result.ReasonCode, call.DryRun, (int)elapsed.TotalMilliseconds);
        span?.SetTag(AgentTelemetryNames.Tool, name).SetTag(AgentTelemetryNames.DryRun, call.DryRun);
        AgentTelemetry.End(span, result.Outcome, result.ReasonCode);
        if (calls is not null && !call.DryRun)
            await calls.RecordAsync(new AgentCallRecord(call.OrgId, AgentCallKind.Tool, result.Outcome, result.ReasonCode, elapsed) { RunId = call.RunId, Tool = name });
        return result;
    }

    private async Task<AgentToolResult> GuardAsync(string name, AgentToolCall call, AgentExecutionLimits limits, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentEngine))
            return Refused(AgentReasons.ToolDisabled);
        if (!limits.AllowedTools.Contains(name, StringComparer.Ordinal))
            return Refused(AgentReasons.ToolNotAllowed);
        if (catalog.Find(name, limits.VersionOf(name)) is not { } tool)
            return Refused(AgentReasons.ToolUnknown);

        var descriptor = tool.Descriptor;
        if (descriptor.FeatureFlag is { } flag && !featureFlags.IsOn(flag))
            return Refused(AgentReasons.ToolDisabled);
        if (AgentJsonSchema.Parse(descriptor.InputSchema).Validate(call.Input) is { Count: > 0 } problems)
            return Refused(AgentReasons.ToolInputInvalid) with { Output = AgentJson.ToElement(new { problems }) };

        var (reached, properties) = await PropertiesOfAsync(call, ct);
        if (!reached || (limits.PropertyIds is { } allowed && properties.Any(id => !allowed.Contains(id))))
            return Refused(AgentReasons.ToolOutOfScope);
        if (await reaches.ReachAsync(call.OrgId, call.UserId, ct) is not { } reach || !await CanAsync(call, descriptor.Permission, properties, ct))
            return Refused(AgentReasons.ToolForbidden);
        if (!await HasModulesAsync(call.OrgId, tool, ct))
            return Refused(AgentReasons.ToolModuleMissing);

        var scope = ScopeOf(limits.PropertyIds, reach);
        if (descriptor.Effect == AgentToolEffect.Read)
            return await ExecuteAsync(descriptor, call, scope, ct);

        if (call.DryRun || limits.Autonomy == AgentAutonomy.TestOnly)
            return await PreviewAsync(descriptor, call, limits, scope, ct);

        return await WriteAsync(descriptor, call, limits, scope, ct);
    }

    private async Task<AgentToolResult> PreviewAsync(AgentToolDescriptor tool, AgentToolCall call, AgentExecutionLimits limits, IReadOnlyList<Guid>? scope, CancellationToken ct)
    {
        var preview = await ExecuteAsync(tool, call with { DryRun = true }, scope, ct);
        if (preview.Outcome is not (AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation))
            return preview;

        return AgentConfirmationRule.Of(tool, preview, limits, await IsAskedByFlowAsync(tool, call, ct)) is { } code
            ? AskFor(code, preview, limits)
            : preview with { Outcome = AgentStepOutcome.Ok };
    }

    private async Task<AgentToolResult> WriteAsync(AgentToolDescriptor tool, AgentToolCall call, AgentExecutionLimits limits, IReadOnlyList<Guid>? scope, CancellationToken ct)
    {
        var hash = AgentToolInput.Fingerprint(tool, call.Input);
        await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db, PostgresAdvisoryLocks.Scope.AgentToolCall, $"{call.OrgId:N}:{call.IdempotencyKey}", ct);
        if (turn is null)
            return Failed(AgentReasons.ToolBusy);

        var known = await db.AgentToolExecutions.AsNoTracking().FirstOrDefaultAsync(e => e.OrgId == call.OrgId && e.Key == call.IdempotencyKey, ct);
        if (known is not null && !string.Equals(known.InputHash, hash, StringComparison.Ordinal))
        {
            logger.LogError("Agent tool {Tool} was called twice with the key of another input in run {RunId}: nothing was done", tool.Name, call.RunId);
            return Refused(AgentReasons.ToolKeyReused);
        }

        if (known is { Outcome: { } outcome })
            return Stored(known, outcome);

        var approved = known is not null;
        var preview = await ExecuteAsync(tool, call with { DryRun = true }, scope, ct);
        var canBeDone = preview.Outcome is AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation;
        if (known is null && !canBeDone)
            return preview;

        // A write already started goes on as it was allowed, and the tool finds what it already did by the key. Only money stops it: it may start again days later, at another price.
        if (canBeDone && (known is null || preview.Confirmation?.Amount is not null) && AgentConfirmationRule.Of(tool, preview, limits, await IsAskedByFlowAsync(tool, call, ct)) is { } code)
        {
            if (!await IsApprovedAsync(tool, call, hash, preview, limits, code, ct))
                return AskFor(code, preview, limits);
            approved = true;
        }

        if (known is null)
            await ClaimAsync(tool, call, hash, ct);

        var result = await ExecuteAsync(tool, call, scope, ct);
        if (result.Outcome == AgentStepOutcome.NeedsConfirmation && approved)
        {
            logger.LogError("Agent tool {Tool} asked for a confirmation it already had in run {RunId}", tool.Name, call.RunId);
            result = Failed(AgentReasons.ToolError);
        }

        await SettleAsync(call, result, ct);
        return result.Outcome == AgentStepOutcome.NeedsConfirmation ? AskFor(result.Confirmation?.Code ?? AgentReasons.ToolNeedsConfirmation, result, limits) : result;
    }

    // A context and a transaction of its own: what a tool leaves half done, or tracked, never ends in the save of the engine.
    private async Task<AgentToolResult> ExecuteAsync(AgentToolDescriptor tool, AgentToolCall call, IReadOnlyList<Guid>? properties, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(call.OrgId);
        var toolScope = scope.ServiceProvider.GetRequiredService<AgentToolScope>();
        toolScope.PropertyIds = properties;
        toolScope.RunId = call.DryRun ? null : call.RunId;
        using var credit = AiCreditScope.Enter(call.OrgId);
        try
        {
            return await scope.ServiceProvider.GetRequiredService<IAgentToolCatalog>().Find(tool.Name, tool.Version)!.ExecuteAsync(call, ct);
        }
        catch (DomainException ex)
        {
            return Refused(CodeOf(ex.Code));
        }
        catch (NotFoundException ex)
        {
            return Refused(CodeOf(ex.Code));
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Agent tool {Tool} got no answer from its service in run {RunId}: {Error}", tool.Name, call.RunId, ex.GetType().Name);
            return Failed(AgentReasons.ToolUnavailable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Agent tool {Tool} failed in run {RunId} of org {OrgId}", tool.Name, call.RunId, call.OrgId);
            return Failed(AgentReasons.ToolError);
        }
    }

    private static string CodeOf(string? code) => code is { Length: > 0 and <= AgentToolExecution.CodeMaxLength } ? code : AgentReasons.ToolError;

    private async Task ClaimAsync(AgentToolDescriptor tool, AgentToolCall call, string hash, CancellationToken ct)
    {
        await WithOwnContextAsync(call.OrgId, async own =>
        {
            own.AgentToolExecutions.Add(new AgentToolExecution
            {
                OrgId = call.OrgId,
                Key = call.IdempotencyKey,
                RunId = call.RunId,
                UserId = call.UserId,
                Tool = tool.Name,
                ToolVersion = tool.Version,
                InputHash = hash,
                StartedAt = clock.GetUtcNow().UtcDateTime,
            });
            try
            {
                await own.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: AgentToolExecution.KeyIndexName })
            {
                throw new InvalidOperationException("The key of an agent tool was taken while its lock was held.", ex);
            }
        });
    }

    // An outcome that is not sure stays open: the same key asks the tool again, which first looks at what is already there.
    private Task SettleAsync(AgentToolCall call, AgentToolResult result, CancellationToken ct) => WithOwnContextAsync(call.OrgId, async own =>
    {
        var row = await own.AgentToolExecutions.SingleAsync(e => e.OrgId == call.OrgId && e.Key == call.IdempotencyKey, ct);
        if (result.Outcome == AgentStepOutcome.NeedsConfirmation)
        {
            own.Remove(row);
        }
        else if (result.Outcome != AgentStepOutcome.Failed)
        {
            row.Outcome = result.Outcome;
            row.ReasonCode = Cut(result.ReasonCode);
            row.ResultJson = AgentJson.Serialize(new StoredResult(result.Output, result.Confirmation, result.Evidence));
            row.CompletedAt = clock.GetUtcNow().UtcDateTime;
        }

        await own.SaveChangesAsync(CancellationToken.None);
    });

    private async Task WithOwnContextAsync(Guid orgId, Func<AppDbContext, Task> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    // The yes is looked for where the person gave it, never taken from who calls: an agent or a script cannot say it was approved.
    private async Task<bool> IsApprovedAsync(
        AgentToolDescriptor tool, AgentToolCall call, string hash, AgentToolResult preview, AgentExecutionLimits limits, string code, CancellationToken ct)
    {
        if (call.RunId is not { } runId)
            return await IsApprovedInRequestAsync(tool, call, hash, preview, limits, code, ct);

        var answers = await db.AgentWaits.AsNoTracking()
            .Where(w => w.OrgId == call.OrgId && w.RunId == runId && w.Tool == tool.Name && w.Option == AgentAnswerOptions.Approve && w.ResolvedByUserId != null)
            .Select(w => new { w.InputHash, w.Amount, w.Currency, w.Code, w.QuestionJson, HasValue = w.ValueJson != null })
            .ToListAsync(ct);
        return answers.Any(answer =>
        {
            var yes = new AgentGivenYes(answer.Code, answer.Amount, answer.Currency, AgentJson.Read<AgentQuestion>(answer.QuestionJson)?.Facts);
            return (string.Equals(answer.InputHash, hash, StringComparison.Ordinal) && AgentConfirmationRule.Covers(yes, code, preview.Confirmation, limits))
                   // The person wrote another amount: it is the limit of this run for this tool, whatever offer comes next.
                   || (answer.HasValue && code == AgentReasons.ToolAmountOverLimit && answer.Code == code && AgentConfirmationRule.IsWithin(yes, preview.Confirmation, limits));
        });
    }

    // Outside a run the yes is the one written in the request to the Builder or of a connected assistant, for the person who made it and for this input only.
    private async Task<bool> IsApprovedInRequestAsync(
        AgentToolDescriptor tool, AgentToolCall call, string hash, AgentToolResult preview, AgentExecutionLimits limits, string code, CancellationToken ct)
    {
        if (AgentRequestAction.RequestOf(call.IdempotencyKey) is not { } requestId)
            return false;

        var json = await db.AgentRequests.AsNoTracking()
            .Where(r => r.Id == requestId && r.OrgId == call.OrgId && r.UserId == call.UserId)
            .Select(r => r.StateJson)
            .FirstOrDefaultAsync(ct);
        return json is not null
               && AgentRequestState.FromStored(json).Action is { ApprovedAt: not null } action
               && string.Equals(action.Tool, tool.Name, StringComparison.Ordinal)
               && string.Equals(action.Key, call.IdempotencyKey, StringComparison.Ordinal)
               && string.Equals(action.InputHash, hash, StringComparison.Ordinal)
               && AgentConfirmationRule.Covers(new AgentGivenYes(action.Code, action.Amount, action.Currency, action.Facts), code, preview.Confirmation, limits);
    }

    private async Task<bool> IsAskedByFlowAsync(AgentToolDescriptor tool, AgentToolCall call, CancellationToken ct)
    {
        if (call.RunId is not { } runId)
            return false;

        if (!_askedByFlow.TryGetValue(runId, out var asked))
        {
            var json = await db.AgentRuns.AsNoTracking()
                .Where(r => r.OrgId == call.OrgId && r.Id == runId)
                .Join(db.AgentFlowVersions, run => run.FlowVersionId, version => version.Id, (_, version) => version.DefinitionJson)
                .FirstOrDefaultAsync(ct);
            _askedByFlow[runId] = asked = json is null ? [] : AgentFlowDefinition.FromStored(json)?.Ask ?? [];
        }

        return asked.Contains(tool.Name, StringComparer.Ordinal);
    }

    private async Task<bool> CanAsync(AgentToolCall call, string permission, IReadOnlyList<Guid> properties, CancellationToken ct)
    {
        if (properties.Count == 0)
            return await access.CanAsync(call.OrgId, call.UserId, permission, null, ct);

        foreach (var property in properties)
        {
            if (!await access.CanAsync(call.OrgId, call.UserId, permission, property, ct))
                return false;
        }

        return true;
    }

    private async Task<bool> HasModulesAsync(Guid orgId, IAgentTool tool, CancellationToken ct)
    {
        var modules = (await CommercialModuleAccess.ResolveAsync(db, orgId, configuration, ct)).Modules;
        return modules.Contains(CommercialAddon.Ai, StringComparer.Ordinal)
               && (tool is not IAgentToolModule { Module: var module } || modules.Contains(module, StringComparer.Ordinal));
    }

    // The houses the input speaks of, read in this organization: an id of somebody else is not found, and an id that is not found is refused.
    private async Task<(bool Reached, IReadOnlyList<Guid> Properties)> PropertiesOfAsync(AgentToolCall call, CancellationToken ct)
    {
        var found = new HashSet<Guid>();
        foreach (var id in Ids(call.Input, "propertyId", "propertyIds"))
        {
            if (!await db.Properties.AsNoTracking().AnyAsync(p => p.Id == id && p.OrgId == call.OrgId, ct))
                return (false, []);
            found.Add(id);
        }

        foreach (var id in Ids(call.Input, "bookingId", "bookingIds"))
        {
            if (await db.Bookings.AsNoTracking().Where(b => b.Id == id && b.OrgId == call.OrgId).Select(b => (Guid?)b.PropertyId).FirstOrDefaultAsync(ct) is not { } property)
                return (false, []);
            found.Add(property);
        }

        foreach (var id in Ids(call.Input, "serviceRequestId", "serviceRequestIds"))
        {
            var request = await db.ServiceRequests.AsNoTracking().Where(r => r.Id == id && r.OrgId == call.OrgId).Select(r => new { r.PropertyId }).FirstOrDefaultAsync(ct);
            if (request is null)
                return (false, []);
            if (request.PropertyId is { } property)
                found.Add(property);
        }

        return (true, [.. found]);
    }

    private static IEnumerable<Guid> Ids(JsonElement input, string single, string many)
    {
        if (input.ValueKind != JsonValueKind.Object)
            yield break;

        if (input.TryGetProperty(single, out var value) && value.ValueKind == JsonValueKind.String)
            yield return Guid.TryParse(value.GetString(), out var id) ? id : Guid.Empty;
        if (input.TryGetProperty(many, out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
                yield return item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var id) ? id : Guid.Empty;
        }
    }

    private static IReadOnlyList<Guid>? ScopeOf(IReadOnlyList<Guid>? limits, AgentReach reach) => (limits, reach.PropertyIds) switch
    {
        (null, null) => null,
        ({ } flow, null) => flow,
        (null, { } person) => [.. person],
        ({ } flow, { } person) => [.. flow.Where(person.Contains)],
    };

    private static AgentToolResult AskFor(string code, AgentToolResult preview, AgentExecutionLimits limits)
    {
        var request = preview.Confirmation;
        var facts = new Dictionary<string, string>(request?.Facts ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        if (request?.Amount is { } amount)
        {
            facts.TryAdd(AgentConfirmationRule.AmountFact, AgentAmounts.Format(amount, request.Currency ?? limits.Currency));
            if (limits.MaxAmount is { } most && AgentConfirmationRule.IsOver(amount, request.Currency, limits))
                facts.TryAdd(AgentConfirmationRule.LimitFact, AgentAmounts.Format(most, limits.Currency));
        }

        return preview with
        {
            Outcome = AgentStepOutcome.NeedsConfirmation,
            ReasonCode = code,
            Confirmation = new AgentConfirmationRequest(code, request?.Amount, request?.Currency ?? limits.Currency, facts, request?.Deadline) { Input = request?.Input },
        };
    }

    private static AgentToolResult Stored(AgentToolExecution row, AgentStepOutcome outcome)
    {
        var stored = AgentJson.Read<StoredResult>(row.ResultJson);
        return new AgentToolResult(outcome, row.ReasonCode ?? AgentReasons.Done, stored?.Output, stored?.Confirmation, stored?.Evidence);
    }

    private static string Cut(string code) => code.Length <= AgentToolExecution.CodeMaxLength ? code : code[..AgentToolExecution.CodeMaxLength];

    private static AgentToolResult Refused(string code) => new(AgentStepOutcome.Rejected, code);

    private static AgentToolResult Failed(string code) => new(AgentStepOutcome.Failed, code);

    private sealed record StoredResult(JsonElement? Output, AgentConfirmationRequest? Confirmation, IReadOnlyList<AgentEvidence>? Evidence);
}
