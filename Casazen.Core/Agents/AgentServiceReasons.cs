namespace Casazen.Core.Agents;

/// <summary>Why a service of the agents is not simply fine, for the platform staff.</summary>
public static class AgentServiceReasons
{
    public const string FlagOff = "flag_off";
    public const string NotConfigured = "not_configured";
    public const string NotUsed = "not_used";
    public const string NoRecentCalls = "no_recent_calls";
    public const string ScriptFailures = "script_failures";
    public const string ScriptIsolationUnavailable = "script_isolation_unavailable";
    public const string WebhookFailures = "webhook_failures";
    public const string PortalFailures = "portal_failures";
}

public static class AgentServiceKeys
{
    public const string AiProvider = "aiProvider";
    public const string Scripts = "scripts";
    public const string Webhooks = "webhooks";
    public const string Portals = "portals";
}
