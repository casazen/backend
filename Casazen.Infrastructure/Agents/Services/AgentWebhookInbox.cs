using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Http;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// Every call is one row of <see cref="AgentToolExecution"/>: its unique key makes a call that comes twice one call, on every server, and the row keeps the declared fields (encrypted)
/// until the flow starts. The queue carries only its id.
/// </summary>
public sealed class AgentWebhookInbox(
    AppDbContext db, IServiceScopeFactory scopes, IAgentRunStarter starter, TimeProvider clock, ILogger<AgentWebhookInbox> logger, IBackgroundJobClient? jobs = null) : IAgentWebhookInbox
{
    public const string Source = "webhook.in";
    public const string RunKeyPrefix = "webhook:";
    public const string Expired = "webhook.expired";
    public const string NotStarted = "webhook.not_started";

    public static readonly TimeSpan LongestWait = TimeSpan.FromHours(24);

    // An unknown address costs the same work as a wrong signature, so the time of the answer tells nothing either.
    private static readonly string Nobody = WebhookSignature.NewSecret();

    public async Task<AgentWebhookReceipt> ReceiveAsync(string triggerKey, AgentWebhookCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);

        var now = clock.GetUtcNow();
        var trigger = await db.AgentTriggers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .FirstOrDefaultAsync(row => row.PublicKey == triggerKey && row.Kind == AgentTriggerKind.Webhook, ct);
        var secret = trigger is { Secret: { Length: > 0 } key, RevokedAt: null } ? key : null;
        if (!WebhookSignature.IsValid(secret ?? Nobody, call.Body.Span, call.Id, call.Timestamp, call.Signature, now.ToUnixTimeSeconds()) || secret is null)
        {
            logger.LogWarning("A call to an agent webhook was refused (address known: {Known})", trigger is not null);
            return AgentWebhookReceipt.Refused;
        }

        if (BodyOf(call.Body) is not { } body)
            return AgentWebhookReceipt.NotAnObject;

        // In a scope of its own: the request may carry the sign-in of somebody else, and what is saved belongs to the organization of the address.
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(trigger!.OrgId);
        var own = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await DeclaredAsync(own, trigger, ct) is not { } declared)
            return AgentWebhookReceipt.Refused;

        var arrivalId = await RecordAsync(own, trigger, call, AgentWebhookFields.Read(body, declared), now.UtcDateTime, ct);
        try
        {
            if (arrivalId is { } id)
                jobs?.Enqueue<AgentWebhookJob>(job => job.DeliverAsync(trigger.OrgId, id, CancellationToken.None));
            return AgentWebhookReceipt.Accepted;
        }
        catch (BackgroundJobClientException ex)
        {
            logger.LogError(ex, "Arrival {ArrivalId} of org {OrgId} did not reach the queue: the caller is asked to send it again", arrivalId, trigger.OrgId);
            return AgentWebhookReceipt.TryAgain;
        }
    }

    public async Task<bool> DeliverAsync(Guid orgId, Guid arrivalId, CancellationToken ct)
    {
        var row = await db.AgentToolExecutions.FirstOrDefaultAsync(e => e.OrgId == orgId && e.Id == arrivalId && e.Tool == Source && e.Outcome == null, ct);
        if (row is null)
            return true;

        var now = clock.GetUtcNow().UtcDateTime;
        if (AgentJson.Read<Arrival>(row.ResultJson) is not { } arrival)
        {
            await CloseAsync(row, AgentStepOutcome.Failed, NotStarted, now, ct);
            return true;
        }

        // What the caller wrote only chooses among the cases of the organization: the starter checks that they are there and that the owner of the flow reaches them.
        var subject = AgentWebhookFields.IdOf(arrival.Fields, AgentWebhookFields.BookingId) is { } bookingId ? new AgentSubject(AgentSubjectTypes.Booking, bookingId)
            : AgentWebhookFields.IdOf(arrival.Fields, AgentWebhookFields.PropertyId) is { } propertyId ? new AgentSubject(AgentSubjectTypes.Property, propertyId)
            : new AgentSubject(AgentSubjectTypes.Organization, orgId);
        var start = await starter.StartAsync(new AgentRunRequest(orgId, arrival.FlowId, subject, AgentTriggerKind.Webhook, $"{RunKeyPrefix}{row.Id:N}"), ct);
        switch (start.Outcome)
        {
            case AgentRunStartOutcome.Started or AgentRunStartOutcome.AlreadyStarted:
                row.RunId = start.Run!.Id;
                await CloseAsync(row, AgentStepOutcome.Ok, AgentReasons.Started, now, ct);
                return true;
            case AgentRunStartOutcome.AlreadyActive when now - row.StartedAt < LongestWait:
                return false;
            default:
                await CloseAsync(row, AgentStepOutcome.Skipped, start.Outcome == AgentRunStartOutcome.AlreadyActive ? Expired : NotStarted, now, ct);
                return true;
        }
    }

    private async Task<Guid?> RecordAsync(AppDbContext own, AgentTrigger trigger, AgentWebhookCall call, JsonElement fields, DateTime now, CancellationToken ct)
    {
        var key = $"{Source}:{trigger.Id:N}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(call.Id!)))}";
        var arrival = new AgentToolExecution
        {
            OrgId = trigger.OrgId,
            Key = key,
            UserId = Source,
            Tool = Source,
            ToolVersion = 1,
            InputHash = Convert.ToHexStringLower(SHA256.HashData(call.Body.Span)),
            ResultJson = AgentJson.Serialize(new Arrival(trigger.FlowId, fields)),
            StartedAt = now,
        };
        own.AgentToolExecutions.Add(arrival);
        try
        {
            await own.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: AgentToolExecution.KeyIndexName })
        {
            own.ChangeTracker.Clear();
            logger.LogInformation("A call to the webhook of agent flow {FlowId} in org {OrgId} came again", trigger.FlowId, trigger.OrgId);

            // The first one may have been saved and never queued: queuing it twice still opens one run.
            return await own.AgentToolExecutions.AsNoTracking().Where(row => row.OrgId == trigger.OrgId && row.Key == key && row.Outcome == null).Select(row => (Guid?)row.Id).FirstOrDefaultAsync(ct);
        }

        await own.AgentTriggers.Where(row => row.Id == trigger.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.LastFiredAt, now), ct);
        logger.LogInformation("Arrival {ArrivalId} for agent flow {FlowId} of org {OrgId}", arrival.Id, trigger.FlowId, trigger.OrgId);
        return arrival.Id;
    }

    /// <summary>The outputs a step reads, with the fields of the call that started the run.</summary>
    internal static async Task<IReadOnlyDictionary<string, JsonElement>> OutputsAsync(AppDbContext db, AgentRun run, AgentRunState state, CancellationToken ct)
    {
        var outputs = state.Outputs();
        if (run.TriggerKind != AgentTriggerKind.Webhook || !run.TriggerKey.StartsWith(RunKeyPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(run.TriggerKey[RunKeyPrefix.Length..], "N", out var arrivalId))
            return outputs;

        var row = await db.AgentToolExecutions.AsNoTracking().FirstOrDefaultAsync(e => e.OrgId == run.OrgId && e.Id == arrivalId && e.Tool == Source, ct);
        return With(outputs, AgentJson.Read<Arrival>(row?.ResultJson)?.Fields ?? AgentJson.Empty);
    }

    /// <summary>The same in a trial, where nobody called: every declared field is there, empty.</summary>
    internal static IReadOnlyDictionary<string, JsonElement> TrialOutputs(AgentFlowDefinition definition, AgentRunState state) =>
        definition.Triggers.FirstOrDefault(trigger => trigger.Kind == AgentTriggerKind.Webhook) is { } trigger ? With(state.Outputs(), AgentWebhookFields.Empty(trigger.Fields)) : state.Outputs();

    private static Dictionary<string, JsonElement> With(IReadOnlyDictionary<string, JsonElement> outputs, JsonElement fields) =>
        new(outputs, StringComparer.Ordinal) { [AgentWebhookFields.OutputKey] = fields };

    // Nothing when the flow was removed or does not start from outside any more: its address is as good as unknown.
    private static async Task<IReadOnlyList<string>?> DeclaredAsync(AppDbContext own, AgentTrigger trigger, CancellationToken ct)
    {
        var json = await own.AgentFlowVersions.AsNoTracking()
            .Where(version => version.OrgId == trigger.OrgId && version.FlowId == trigger.FlowId
                              && own.AgentFlows.Any(flow => flow.Id == trigger.FlowId && flow.DeletedAt == null && flow.ActiveVersion == version.Number))
            .Select(version => version.DefinitionJson)
            .FirstOrDefaultAsync(ct);
        return json is null ? null : AgentFlowDefinition.FromStored(json)?.Triggers.FirstOrDefault(start => start.Kind == AgentTriggerKind.Webhook)?.Fields;
    }

    private static JsonElement? BodyOf(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty)
            return AgentJson.Empty;

        try
        {
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes.Span);
            return StrictJson.TryRead(text, out var value) && value.Value.ValueKind == JsonValueKind.Object ? value : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private async Task CloseAsync(AgentToolExecution row, AgentStepOutcome outcome, string code, DateTime now, CancellationToken ct)
    {
        row.Outcome = outcome;
        row.ReasonCode = code;
        row.CompletedAt = now;
        // Without a run nobody will read the fields, and whatever they hold has no reason to stay.
        if (row.RunId is null)
            row.ResultJson = null;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Arrival {ArrivalId} of org {OrgId} ended: {Outcome} {Code}", row.Id, row.OrgId, outcome, code);
    }

    private sealed record Arrival(Guid FlowId, JsonElement Fields);
}
