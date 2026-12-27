namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>The names of what the spans and the measures of the agents say. Each one holds an identifier, a technical name, a code or a number.</summary>
public static class AgentTelemetryNames
{
    public const string Org = "casazen.org.id";
    public const string Run = "casazen.run.id";
    public const string Flow = "casazen.flow.id";
    public const string FlowVersion = "casazen.flow.version";
    public const string Specialist = "casazen.specialist";
    public const string Trigger = "casazen.trigger";
    public const string Status = "casazen.run.status";
    public const string StepNumber = "casazen.step.number";
    public const string StepKind = "casazen.step.kind";
    public const string Tool = "casazen.tool";
    public const string Check = "casazen.check";
    public const string Outcome = "casazen.outcome";
    public const string Reason = "casazen.reason";
    public const string Tokens = "casazen.tokens";
    public const string Calls = "casazen.calls";
    public const string Evaluation = "casazen.evaluation";
    public const string DryRun = "casazen.dry_run";
    public const string Provider = "casazen.provider";
    public const string Model = "casazen.model";
    public const string Result = "casazen.result";
    public const string Knowledge = "casazen.knowledge";
    public const string Stage = "casazen.stage";
    public const string Alert = "casazen.alert";
    public const string Portal = "casazen.portal";
    public const string PortalPart = "casazen.portal.part";
    public const string PortalOperation = "casazen.portal.operation";
    public const string Peer = "casazen.peer";
    public const string ErrorType = "error.type";
}
