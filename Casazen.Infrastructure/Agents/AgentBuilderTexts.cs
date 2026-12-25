using System.Globalization;
using System.Resources;

namespace Casazen.Infrastructure.Agents;

/// <summary>What the Builder says by itself, in the language of the request and in Italian when that language is not there. What the AI writes does not pass here.</summary>
public static class AgentBuilderTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.AgentBuilderTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(AgentBuilderTexts).Assembly);

    public static bool IsItalian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "it" or "iv";

    public static string Of(string key, params object?[] values)
    {
        var text = Resources.GetString(key, CultureInfo.CurrentUICulture) ?? throw new InvalidOperationException($"The text {key} of the Builder does not exist.");
        return values.Length == 0 ? text : string.Format(CultureInfo.CurrentCulture, text, values);
    }
}
