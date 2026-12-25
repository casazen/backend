using System.Diagnostics;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;

namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>
/// One part of the work on a connected site: which site and operation of the catalog, how it ended and why. Who signed in, what was typed, the address of the page and what the page said
/// have no place here.
/// </summary>
internal sealed class PortalTrace : IDisposable
{
    public const string Access = "access";
    public const string Code = "code";
    public const string Assisted = "assisted";
    public const string Work = "work";
    public const string Check = "check";
    public const string Repair = "repair";

    private const string SpanPrefix = "agent.portal.";

    private readonly string _part;
    private readonly Activity? _span;
    private readonly long _started = Stopwatch.GetTimestamp();
    private string? _portal;
    private bool _ended;

    private PortalTrace(string part, Guid orgId, Guid? runId)
    {
        _part = part;
        _span = AgentTelemetry.Start(SpanPrefix + part)?.SetTag(AgentTelemetryNames.Org, orgId).SetTag(AgentTelemetryNames.Run, runId).SetTag(AgentTelemetryNames.PortalPart, part);
    }

    public static PortalTrace Start(string part, Guid orgId, Guid? runId = null) => new(part, orgId, runId);

    public PortalTrace On(PortalCard? card, PortalOperation? operation = null)
    {
        _portal = card?.Key ?? _portal;
        _span?.SetTag(AgentTelemetryNames.Portal, _portal);
        if (operation is not null)
            _span?.SetTag(AgentTelemetryNames.PortalOperation, operation.Key);
        return this;
    }

    public void Acted(int times) => _span?.SetTag(AgentTelemetryNames.Calls, times);

    public string End(string reasonCode)
    {
        End(OutcomeOf(reasonCode), reasonCode);
        return reasonCode;
    }

    // Left without a word: something was thrown.
    public void Dispose()
    {
        if (!_ended)
            End(PortalAccessOutcome.Failed, AgentReasons.ToolError);
        _span?.Dispose();
    }

    internal static PortalAccessOutcome OutcomeOf(string reasonCode) => reasonCode switch
    {
        PortalReasons.SignedIn or PortalReasons.SignedInByPerson or PortalReasons.SessionReused or PortalReasons.CodeAccepted or PortalReasons.PageRepaired
            or PortalReasons.ReadDone or PortalReasons.Submitted or PortalReasons.AlreadyDone => PortalAccessOutcome.Ok,
        PortalReasons.SubmitRejected or PortalReasons.FileRejected => PortalAccessOutcome.Rejected,
        _ when PortalReasons.IsRefusal(reasonCode) => PortalAccessOutcome.Rejected,
        PortalReasons.CodeAwaited or PortalReasons.CodeExpired or PortalReasons.ConsentMissing or PortalReasons.NotConnected or PortalReasons.Revoked or PortalReasons.InputMissing
            => PortalAccessOutcome.NeedsPerson,
        _ when PortalReasons.IsAccess(reasonCode) => PortalAccessOutcome.NeedsPerson,
        _ => PortalAccessOutcome.Failed,
    };

    private void End(PortalAccessOutcome outcome, string reasonCode)
    {
        if (_ended)
            return;

        _ended = true;
        _span?.SetTag(AgentTelemetryNames.Outcome, AgentTelemetry.CodeOf(outcome)).SetTag(AgentTelemetryNames.Reason, reasonCode);
        if (outcome == PortalAccessOutcome.Failed)
            _span?.SetStatus(ActivityStatusCode.Error);
        AgentMetrics.PortalWorked(_part, _portal, outcome, reasonCode, Stopwatch.GetElapsedTime(_started));
    }
}
