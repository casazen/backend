using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Routines.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Routines.Services;

namespace Casazen.Tests.Unit.Agents.Builder;

/// <summary>The Builder of an organization that bought everything, with every function of CasaZen switched on: the longest instructions the model can be given.</summary>
internal static class BuilderWholeCatalog
{
    private sealed class AllOn : IFeatureFlags
    {
        public bool IsEnabled(string flag) => true;
    }

    private static readonly IFeatureFlags Flags = new AllOn();

    public static AgentFlowVocabulary Vocabulary { get; } = VocabularyOf();

    public static IReadOnlyList<AgentToolDescriptor> Tools { get; } = [.. AgentParts.Tools.GroupBy(tool => tool.Name, StringComparer.Ordinal).Select(versions => versions.Last())];

    public static BuilderAbilities Abilities { get; } = AbilitiesOf();

    /// <summary>The same with the recipes of the Builder.</summary>
    public static BuilderAbilities Skilled { get; } = BuilderCatalog.WithRecipes(Abilities, "it");

    public static BuilderContext Context(AgentRequestState state, BuilderAbilities? abilities = null) => BuilderSamples.Context(state, abilities ?? Abilities);

    private static AgentFlowVocabulary VocabularyOf()
    {
        var events = Enum.GetValues<RoutineEventType>().Where(type => RoutineEventCatalog.IsAvailable(type, Flags)).ToList();
        return new AgentFlowVocabulary(
            [.. AgentParts.Tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal)], AgentParts.Checks, [.. AgentParts.Skills.Select(skill => skill.Name)],
            [.. events.Select(AgentVocabulary.NameOf)], [.. events.Where(TimeTrigger.StayKinds.ContainsKey).Select(AgentVocabulary.NameOf)]);
    }

    private static BuilderAbilities AbilitiesOf()
    {
        var names = Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        return new BuilderAbilities(new AgentReach(new HostScope(Guid.NewGuid()), null, IsAdministrator: true), new AgentOrgSettings(), Vocabulary)
        {
            HasAi = true,
            Tools = Tools,
            Words = BuilderCatalog.WordsOf(Tools, AgentParts.TextSources),
            Kinds = Enum.GetValues<AgentStepKind>().ToHashSet(),
            Targets = new Dictionary<AgentStepKind, IReadOnlyList<AgentStepTarget>>
            {
                [AgentStepKind.Webhook] = [new AgentStepTarget("ordini.example.com", "calls the service at ordini.example.com, whose address was already confirmed")],
                [AgentStepKind.Builtin] = [.. AgentParts.BuiltinWorks.Select(work => new AgentStepTarget(work.Target, work.Meaning))],
                [AgentStepKind.Browser] = [new AgentStepTarget("ross1000.lombardia:send", "sends the monthly data on the arrivals to the site of the region")],
            },
            Skills = [.. AgentParts.Skills.OrderBy(skill => skill.Name, StringComparer.Ordinal)],
            Specialists = [.. new AgentSpecialists().All.Where(specialist => specialist.UsesAi && specialist.Tools.Any(names.Contains))],
            Ready = ReadyFlows(),
            TakesCalls = true,
            Routine = RoutineProposalService.AbilitiesOf(Flags),
            RoutineAmongSteps = true,
            Pages = AgentPages.All,
        };
    }

    private static List<BuilderReadyFlow> ReadyFlows()
    {
        var templates = new AgentFlowTemplates(AgentParts.FlowTemplates);
        return
        [
            .. templates.All.Select(template =>
            {
                var scripts = templates.ScriptsOf(template.Key, "it");
                return new BuilderReadyFlow(template.Key, template.Name.It, template.Description.It, BuilderCatalog.WithFunctions(templates.DefinitionOf(template.Key, "it", null)!, scripts), scripts);
            }),
        ];
    }
}
