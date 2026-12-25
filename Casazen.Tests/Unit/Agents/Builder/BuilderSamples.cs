using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Infrastructure.Agents.Services.Builder;

namespace Casazen.Tests.Unit.Agents.Builder;

internal static class BuilderSamples
{
    public static readonly AgentRequestName Trastevere = Name(AgentRequestNameKind.House, "Casa Trastevere");
    public static readonly AgentRequestName Navigli = Name(AgentRequestNameKind.House, "Casa Navigli");
    public static readonly AgentRequestName MarcoRiva = Name(AgentRequestNameKind.Supplier, "Marco Riva TEST");
    public static readonly AgentRequestName MarcoSala = Name(AgentRequestNameKind.Supplier, "Marco Sala TEST");
    public static readonly AgentRequestName Splendor = Name(AgentRequestNameKind.Supplier, "Pulizie Splendor TEST");

    public static readonly BuilderPlaces Places = new([Trastevere, Navigli], [MarcoRiva, MarcoSala, Splendor], [], [], ["Casa Trastevere", "Casa Navigli", "Roma"]);

    public static BuilderAbilities Abilities { get; } = new(new AgentReach(new HostScope(Guid.NewGuid()), null, IsAdministrator: true), new AgentOrgSettings(), AgentFlowSamples.Vocabulary);

    public static BuilderContext Context(AgentRequestState state, BuilderAbilities? abilities = null) => new(Guid.NewGuid(), "user", abilities ?? Abilities, Places, [], state, new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc), "agents");

    public static AgentRequestName Name(AgentRequestNameKind kind, string label, string? words = null) => new(kind, words ?? label, Guid.NewGuid().ToString("D"), label);

    public static AgentFlowView Flow(string name, AgentFlowDefinition definition) => new(
        new AgentFlow { Id = Guid.NewGuid(), Name = name }, new AgentFlowVersion(), definition, CanEdit: true, new AgentFlowStats(0, 0, 0, 0), new Dictionary<string, string?>());
}
