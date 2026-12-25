using System.Globalization;
using System.Resources;
using Casazen.Infrastructure.Agents.Services;

namespace Casazen.Infrastructure.Agents;

/// <summary>What the code says to a person when it does a step by itself: AgentPilotTexts.resx (Italian) and .en.resx (English), with the same keys.</summary>
public static class AgentPilotTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.AgentPilotTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(AgentPilotTexts).Assembly);

    public static string Get(string key, string? language) =>
        Resources.GetString(key, CultureOf(language)) ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}.");

    /// <summary>The question with the reason before it, in the words the history gives to <paramref name="code"/>.</summary>
    public static string WithReason(string key, string code, string? language) =>
        AgentStayTexts.Resources.GetString($"AgentReason{AgentTextKeys.Pascal(code)}", CultureOf(language)) is { Length: > 0 } reason ? $"{reason}. {Get(key, language)}" : Get(key, language);

    private static CultureInfo CultureOf(string? language) => CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it");
}
