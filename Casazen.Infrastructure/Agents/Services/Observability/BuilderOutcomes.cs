namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>How a request to the Builder ends, for <see cref="AgentMetrics.RequestEnded"/>.</summary>
public static class BuilderOutcomes
{
    public const string FirstTry = "first_try";
    public const string Corrected = "corrected";
    public const string Refused = "refused";
    public const string Abandoned = "abandoned";
    public const string NotPossible = "not_possible";
}
