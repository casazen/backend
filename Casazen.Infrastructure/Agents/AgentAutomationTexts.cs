using System.Globalization;
using System.Resources;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words of the scripts, of the calls to and from other services and of the updates of the flows, with the same keys in Italian and in English.</summary>
public static class AgentAutomationTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.AgentAutomationTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(AgentAutomationTexts).Assembly);

    public static AgentFlowText Of(string key, params object[] values) => new(Get(key, "it", values), Get(key, "en", values));

    private static string Get(string key, string language, object[] values)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        var text = Resources.GetString(key, culture) ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}.");
        return values.Length == 0 ? text : string.Format(culture, text, values);
    }
}
