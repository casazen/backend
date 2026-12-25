using System.Globalization;
using System.Resources;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words of the recipes of the Builder: what they are called, what they write, and how else people ask for them.</summary>
public static class BuilderRecipeTexts
{
    public static ResourceManager Resources { get; } = new("Casazen.Infrastructure.Agents.BuilderRecipeTexts", typeof(BuilderRecipeTexts).Assembly);

    public static string Get(string key, string language) =>
        Resources.GetString(key, CultureInfo.GetCultureInfo(language)) ?? throw new InvalidOperationException($"The text {key} of the recipes does not exist.");
}
