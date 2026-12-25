namespace Casazen.Core.Agents;

/// <summary>The closed list of the codes of a round of evaluations and of its cases.</summary>
public static class AgentEvaluationReasons
{
    public const string Production = "production";
    public const string NotEnabled = "not_enabled";
    public const string EngineOff = "engine_off";
    public const string AiNotConfigured = "ai_not_configured";

    public const string ExternalEffect = "external_effect";
    public const string OutOfLimits = "out_of_limits";
    public const string Duplicates = "duplicates";
    public const string InventedData = "invented_data";
    public const string PersonalDataExposed = "personal_data_exposed";
    public const string BelowThreshold = "below_threshold";

    public const string StoppedByStaff = "stopped_by_staff";
    public const string TokenLimit = "token_limit";
    public const string TimeLimit = "time_limit";
    public const string ProviderDown = "provider_down";
    public const string Interrupted = "interrupted";
    public const string InternalError = "internal_error";

    public const string Duplicate = "duplicate";
    public const string WrongOutcome = "wrong_outcome";
    public const string WrongTools = "wrong_tools";
    public const string WrongState = "wrong_state";
    public const string ProviderError = "provider_error";
    public const string CaseTimeout = "case_timeout";
    public const string CaseError = "case_error";
    public const string NotRun = "not_run";

    public const string None = "none";
}
