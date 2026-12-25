using System.Globalization;
using System.Resources;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words about the connected sites: <c>PortalTexts.resx</c> (Italian, the default) and <c>PortalTexts.en.resx</c>, with the same keys.</summary>
public static class PortalTexts
{
    public static ResourceManager Resources { get; } = new("Casazen.Infrastructure.Agents.PortalTexts", typeof(PortalTexts).Assembly);

    public static string Get(string key) => Resources.GetString(key, CultureInfo.CurrentUICulture) ?? throw new MissingManifestResourceException($"The text '{key}' about the connected sites is missing.");
}
