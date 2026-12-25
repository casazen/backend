using System.Globalization;
using System.Resources;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words of the tool, the control and the ready flow of the payment of a supplier: SupplierPaymentAgentTexts.resx (Italian) and .en.resx (English), with the same keys.</summary>
public static class SupplierPaymentAgentTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.SupplierPaymentAgentTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(SupplierPaymentAgentTexts).Assembly);

    public static AgentFlowText Of(string key) => new(Get(key, "it"), Get(key, "en"));

    public static string Get(string key, string? language) =>
        Resources.GetString(key, CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it"))
        ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}.");
}
