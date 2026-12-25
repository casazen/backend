using System.Globalization;
using System.Resources;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words of the agents that look after bookings, changes of stay and guests: AgentStayTexts.resx (Italian) and .en.resx (English), with the same keys.</summary>
public static class AgentStayTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.AgentStayTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(AgentStayTexts).Assembly);

    public static AgentFlowText Of(string key) => new(Get(key, "it"), Get(key, "en"));

    /// <summary>For the person who is reading now, in the language of the request.</summary>
    public static string Say(string key, params object[] values) => string.Format(CultureInfo.CurrentCulture, Get(key, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName), values);

    public static string Get(string key, string? language) =>
        Resources.GetString(key, CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it"))
        ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}.");
}
