using System.Globalization;
using System.Resources;
using Casazen.Core.Marketing;

namespace Casazen.Infrastructure.Marketing;

// The words of the preset templates: MarketingTemplateTexts.resx (Italian) and .en.resx (English), with the same keys and the same variables.
public static class MarketingTemplateTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Marketing.MarketingTemplateTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(MarketingTemplateTexts).Assembly);

    private static string Get(string key, string language) =>
        Resources.GetString(key, CultureInfo.GetCultureInfo(language))
        ?? throw new MissingManifestResourceException($"Template text '{key}' is missing from {ResourceName}.");

    public static string Name(string template, string language) => Get($"{template}_Name", language);

    public static string Description(string template, string language) => Get($"{template}_Description", language);

    public static MarketingTemplateContent Content(string template, string language) => new(
        Get($"{template}_Subject", language),
        Get($"{template}_Preheader", language),
        Get($"{template}_Headline", language),
        Get($"{template}_Body", language),
        Get($"{template}_CallToAction", language));

    public static string VariableLabel(string variable, string language) => Get($"Variable_{variable}", language);

    // "Lucca, Pisa e Viareggio": the places of a content for all the homes, in the words of the template.
    public static string Places(IReadOnlyList<string> places, string language) => places.Count switch
    {
        0 => string.Empty,
        1 => places[0],
        _ => $"{string.Join(", ", places.Take(places.Count - 1))} {Get("Places_And", language)} {places[^1]}",
    };
}
