using System.Globalization;
using System.Resources;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words of the tools, the controls and the ready flow of the compliance: ComplianceAgentTexts.resx (Italian) and .en.resx (English), with the same keys.</summary>
public static class ComplianceAgentTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.ComplianceAgentTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(ComplianceAgentTexts).Assembly);

    public static AgentFlowText Of(string key) => new(Get(key, "it"), Get(key, "en"));

    public static string Get(string key, string? language) =>
        Resources.GetString(key, CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it"))
        ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}.");
}
