using Casazen.Infrastructure.Agents;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

/// <summary>
/// The tasks CasaZen wrote for the steps of its ready flows. Their rules are in the code too, so the code can follow them by itself. The first word a person changes gives the step back to
/// the AI: only the AI can tell what the new text asks.
/// </summary>
internal static class AgentReadyTasks
{
    private static readonly Dictionary<string, string> Languages = Build();

    public static string? LanguageOf(string? message) => message is null ? null : Languages.GetValueOrDefault(message.Trim());

    private static Dictionary<string, string> Build()
    {
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var language in new[] { "it", "en" })
        {
            foreach (var key in new[] { "AgentTemplateCleaningsBetweenStaysTaskOrganize", "AgentTemplateCleaningsBetweenStaysTaskGuest" })
                known[AgentCatalogTexts.Get(key, language).Trim()] = language;
            foreach (var key in new[] { "AgentTemplateOneMoreNightTaskRead", "AgentTemplateOneMoreNightTaskOffer", "AgentTemplateHouseGuideTaskWrite" })
                known[AgentStayTexts.Get(key, language).Trim()] = language;
            known[ComplianceAgentTexts.Get("AgentTemplateReceiptsAndSubmissionsTaskExplain", language).Trim()] = language;
        }

        return known;
    }
}
