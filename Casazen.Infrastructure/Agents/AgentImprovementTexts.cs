using System.Globalization;
using System.Resources;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words of the improvements, with the same keys in Italian and in English.</summary>
public static class AgentImprovementTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.AgentImprovementTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(AgentImprovementTexts).Assembly);

    public static AgentFlowText Of(string key, params object[] values)
    {
        return new AgentFlowText(In("it"), In("en"));

        string In(string language)
        {
            var culture = CultureInfo.GetCultureInfo(language);
            return Find(key, culture, values) ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}.");
        }
    }

    public static string? Find(string key, CultureInfo culture, params object[] values) =>
        Resources.GetString(key, culture) is { } text ? string.Format(culture, text, values) : null;
}
