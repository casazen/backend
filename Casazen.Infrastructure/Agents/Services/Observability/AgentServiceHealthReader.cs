using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>Whether what the agents lean on works, from how the last calls went. Nothing is called to find out: a check of its own would cost, and would say less.</summary>
public sealed class AgentServiceHealthReader(
    AppDbContext db, AgentHealthQueries queries, IAiRuntimeSettings settings, IFeatureFlags featureFlags, IOptions<AgentObservabilityOptions> options, TimeProvider clock)
{
    private const double DegradedRatio = 0.2;

    private static readonly TimeSpan Window = TimeSpan.FromHours(1);
    private static readonly TimeSpan PortalWindow = TimeSpan.FromDays(1);

    private sealed record Ended(string? Reason, bool Failed, int Count);

    public async Task<IReadOnlyList<AgentServiceHealth>> ReadAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var calls = await queries.Calls(now - Window)
            .Where(call => call.Kind != AgentCallKind.Tool)
            .GroupBy(call => new { call.Kind, call.ReasonCode, call.Outcome })
            .Select(group => new { group.Key.Kind, group.Key.ReasonCode, group.Key.Outcome, Count = group.Count() })
            .ToListAsync(ct);

        List<Ended> Of(AgentCallKind kind, Func<string?, AgentStepOutcome, bool> failed) =>
            [.. calls.Where(call => call.Kind == kind).Select(call => new Ended(call.ReasonCode, failed(call.ReasonCode, call.Outcome), call.Count))];

        var ai = (await settings.GetEffectiveAsync(ct)).IsExternalProviderActive()
            ? Judge(Of(AgentCallKind.Model, (reason, _) => AgentRunResults.ProviderErrorCodes.Contains(reason)), reason => reason)
            : (AgentServiceStatus.Off, AgentServiceReasons.NotConfigured);
        var scripts = featureFlags.IsOn(FeatureFlags.AgentScripts)
            ? Judge(
                Of(AgentCallKind.Script, (_, outcome) => outcome == AgentStepOutcome.Failed),
                reason => reason == AgentScriptReasons.IsolationUnavailable ? AgentServiceReasons.ScriptIsolationUnavailable : AgentServiceReasons.ScriptFailures)
            : (AgentServiceStatus.Off, AgentServiceReasons.FlagOff);
        var webhooks = featureFlags.IsOn(FeatureFlags.AgentWebhooks)
            ? Judge(Of(AgentCallKind.Webhook, (_, outcome) => outcome == AgentStepOutcome.Failed), _ => AgentServiceReasons.WebhookFailures)
            : (AgentServiceStatus.Off, AgentServiceReasons.FlagOff);
        var portals = await PortalsAsync(now, ct);

        return
        [
            new(AgentServiceKeys.AiProvider, ai.Item1, ai.Item2, now),
            new(AgentServiceKeys.Scripts, scripts.Item1, scripts.Item2, now),
            new(AgentServiceKeys.Webhooks, webhooks.Item1, webhooks.Item2, now),
            new(AgentServiceKeys.Portals, portals.Status, portals.Reason, now),
        ];
    }

    private async Task<(AgentServiceStatus Status, string? Reason)> PortalsAsync(DateTime now, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentBrowser))
            return (AgentServiceStatus.Off, AgentServiceReasons.FlagOff);
        if (!await db.PortalConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AnyAsync(portal => portal.Status == PortalConnectionStatus.Connected, ct))
            return (AgentServiceStatus.Off, AgentServiceReasons.NotUsed);

        var from = now - PortalWindow;
        var accesses = await db.PortalAccessLogs.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(access => access.At >= from)
            .GroupBy(access => access.Outcome)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToListAsync(ct);
        // A browser that does not answer opens no site, so nothing of it is among the accesses.
        var unopened = await queries.Calls(from)
            .Where(call => call.Kind == AgentCallKind.Tool && (call.ReasonCode == PortalReasons.BrowserFailed || call.ReasonCode == PortalReasons.BrowserUnavailable))
            .CountAsync(ct);
        return Judge(
            [.. accesses.Select(access => new Ended(null, access.Key == PortalAccessOutcome.Failed, access.Count)), new Ended(null, true, unopened)], _ => AgentServiceReasons.PortalFailures);
    }

    private (AgentServiceStatus Status, string? Reason) Judge(IReadOnlyList<Ended> calls, Func<string?, string?> reasonOf)
    {
        var total = calls.Sum(call => call.Count);
        if (total == 0)
            return (AgentServiceStatus.Ok, AgentServiceReasons.NoRecentCalls);

        var failed = calls.Where(call => call.Failed).ToList();
        var ratio = (double)failed.Sum(call => call.Count) / total;
        if (ratio < DegradedRatio)
            return (AgentServiceStatus.Ok, null);

        var alerts = options.Value.Alerts;
        return (
            total >= alerts.ProviderMinCalls && ratio >= alerts.ProviderErrorRatio ? AgentServiceStatus.Down : AgentServiceStatus.Degraded,
            reasonOf(failed.MaxBy(call => call.Count)!.Reason));
    }
}
