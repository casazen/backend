namespace Casazen.Core.Agents.Contracts;

public interface IAgentTokenLedger
{
    Task RecordAsync(Guid orgId, string purpose, long tokens, CancellationToken ct);
}

public static class AgentTokenPurposes
{
    public const string Agents = "agents";

    public const string Updates = "updates";

    public static bool IsKnown(string purpose) => purpose is Agents or Updates;
}
