using Casazen.Core.Agents.Services;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    /// <summary>What to ask the agents of the management in the demo: each request finds its data there, a house with a price, an owner with a house, a house left halfway.</summary>
    public static IReadOnlyList<DemoAgentRequestTemplate> ManagementAgentRequests { get; } =
    [
        new(AgentSpecialistKeys.Prices, "villa-lago", null, "Alza del 10% i prezzi di luglio di Villa Lago.", "Raise the prices of Villa Lago by 10% in July.", Scenario.ManagementAgents),
        new(
            AgentSpecialistKeys.Accounting, "casa-trastevere", "mario-rossi", "Fammi un report dei pagamenti dell'ultimo mese del proprietario Rossi.",
            "Make me a report of last month's payments to the owner Rossi.", Scenario.ManagementAgents),
        new(AgentSpecialistKeys.Properties, DraftKey, null, "Continua a preparare il monolocale: che cosa manca?", "Go on with the studio flat: what is missing?", Scenario.ManagementAgents),
    ];
}

public sealed record DemoAgentRequestTemplate(string Specialist, string PropertyKey, string? OwnerKey, string Italian, string English, string Scenario);
