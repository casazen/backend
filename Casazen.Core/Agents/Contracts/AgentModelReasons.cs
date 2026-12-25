namespace Casazen.Core.Agents.Contracts;

/// <summary>The stable codes in <see cref="AgentModelReply.Text"/> when the kind is <see cref="AgentModelReplyKind.Unavailable"/> or <see cref="AgentModelReplyKind.OutOfCredit"/>.</summary>
public static class AgentModelReasons
{
    public const string NotConfigured = "not_configured";

    public const string OutOfCredit = "out_of_credit";

    public const string PlatformBudget = "platform_budget_exhausted";

    public const string ProviderError = "provider_error";

    public const string ProviderTimeout = "provider_timeout";

    public const string MalformedResponse = "malformed_response";

    public const string Refused = "refused";

    public const string UnknownTool = "unknown_tool";

    public const string InvalidArguments = "invalid_arguments";

    public const string InvalidAnswer = "invalid_answer";

    public const string EmptyAnswer = "empty_answer";
}
