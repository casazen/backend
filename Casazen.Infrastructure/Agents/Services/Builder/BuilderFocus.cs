using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// What is described to the model that writes a flow: the functions of the job and what goes with them. All the rest is only named, and what the plan then uses of it is described in
/// the correction.
/// </summary>
internal sealed record BuilderFocus(IReadOnlyList<AgentToolDescriptor> Functions)
{
    private const int MostFunctions = 8;

    // The functions of the job are always described. The ones that only look near it stop here: the arguments of some of them are as long as five others.
    private const long MostTokensOfNear = 1_500;

    private const int MostSpecialists = 3;

    public IReadOnlyList<BuilderReadyFlow> Ready { get; init; } = [];

    /// <summary>None when the flow starts from one that is there: it already says more than a card.</summary>
    public IReadOnlyList<KnowledgeCard> Cards { get; init; } = [];

    public IReadOnlyList<AgentSpecialistCard> Specialists { get; init; } = [];

    public bool Routines { get; init; }

    public bool Scripts { get; init; }

    /// <summary>A payment nobody asked for is refused when the plan comes back: shown among the targets, it was taken as the job nearest to «avvisami quando confermano».</summary>
    public bool Pays { get; init; } = true;

    public bool Describes(string function) => Functions.Any(tool => tool.Name == function);

    /// <param name="flows">The flows of the person the new one may be a change of.</param>
    public static BuilderFocus Of(BuilderContext context, Understanding said, IEnumerable<AgentFlowView> flows, AgentRequestProposal? previous)
    {
        var abilities = context.Abilities;
        var words = $"{context.Said}\n{said.Wish}";
        var definitions = flows.Select(flow => flow.Definition).Concat(previous is null ? [] : [previous.Definition]).ToList();
        IReadOnlyList<BuilderReadyFlow> ready = definitions.Count > 0 ? [] : abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready) is { } named
            ? [named]
            : [.. context.Near.Ready(words).Where(flow => flow.IsForPeople).Take(1)];

        var wanted = said.Functions.Select(name => BuilderPlanRepair.Known(name, abilities.Vocabulary.Tools)).Concat(definitions.SelectMany(BuilderFlowText.FunctionsOf)).Distinct(StringComparer.Ordinal).ToList();
        var learned = ready.FirstOrDefault(flow => !flow.IsForPeople);
        var routines = abilities.Routine is not null && (said.Routine || definitions.Exists(HasRoutine) || (learned is null ? wanted.Count == 0 : learned.Routines.Count > 0));
        var onlyRoutines = said.Routine && wanted.Count == 0;

        var functions = wanted.Select(abilities.Find).OfType<AgentToolDescriptor>().ToList();
        if (learned is not null)
            functions.AddRange(BuilderFlowText.FunctionsOf(learned.Definition).Except(wanted, StringComparer.Ordinal).Select(abilities.Find).OfType<AgentToolDescriptor>());
        else if (!onlyRoutines)
            functions.AddRange(WithRoom(functions, context.Near.Functions(words).Except(wanted, StringComparer.Ordinal).Select(abilities.Find).OfType<AgentToolDescriptor>()));

        return new BuilderFocus(functions)
        {
            Ready = !onlyRoutines ? ready : learned is null ? [] : [learned],
            Cards = learned is null && definitions.Count == 0 ? context.Near.Cards(context.Said) : [],
            Specialists = learned is null || learned.Definition.UsesAi() ? SpecialistsOf(abilities, functions) : [],
            Routines = routines,
            Scripts = !onlyRoutines && abilities.Kinds.Contains(AgentStepKind.Script),
            Pays = definitions.Count > 0 || learned?.Definition.Steps.Any(step => step.Target == AgentBuiltinKeys.SupplierPayment) == true || !BuilderTrade.NeverSpokeOfPaying(context.Said, wanted),
        };
    }

    /// <summary>What a plan needs to be put right: only what it uses, and what looks like the names it got wrong.</summary>
    public BuilderFocus For(PlanAnswer plan, IReadOnlyList<BuilderProblem> problems, BuilderContext context)
    {
        var abilities = context.Abilities;
        if (plan.Steps is not { Count: > 0 } steps)
            return this;

        var used = steps.SelectMany(step => step.Tools ?? []).ToList();
        var alike = used.Where(name => abilities.Find(name) is null).SelectMany(name => context.Near.Functions(name.Replace('.', ' ').Replace('_', ' '), 3));
        var functions = used.Concat(alike).Distinct(StringComparer.Ordinal).Select(abilities.Find).OfType<AgentToolDescriptor>().ToList();
        return new BuilderFocus(functions.Count > 0 ? functions : Functions)
        {
            Pays = Pays,
            Ready = [.. abilities.Ready.Where(flow => flow.Key == plan.Ready)],
            Specialists = steps.Any(step => IsOf(step, AgentStepKind.Agent)) ? SpecialistsOf(abilities, functions) : [],
            Routines = abilities.Routine is not null && steps.Any(step => IsOf(step, AgentStepKind.Routine)),
            Scripts = abilities.Kinds.Contains(AgentStepKind.Script) && (steps.Any(step => IsOf(step, AgentStepKind.Script)) || problems.Any(problem => problem.Code is BuilderProblem.NamesSomebody or BuilderProblem.WhyMissing or BuilderArchitect.AgentNotNeeded)),
        };
    }

    /// <summary>The ones near the job that can be added to the ones it needs.</summary>
    public static IReadOnlyList<AgentToolDescriptor> WithRoom(IReadOnlyCollection<AgentToolDescriptor> needed, IEnumerable<AgentToolDescriptor> near)
    {
        var room = MostTokensOfNear - needed.Sum(BuilderPrompts.TokensOf);
        var fitting = new List<AgentToolDescriptor>();
        foreach (var tool in near.Take(Math.Max(0, MostFunctions - needed.Count)))
        {
            if (BuilderPrompts.TokensOf(tool) is var tokens && tokens <= room)
            {
                room -= tokens;
                fitting.Add(tool);
            }
        }

        return fitting;
    }

    private static bool IsOf(PlanStep step, AgentStepKind kind) => string.Equals(step.Kind, kind.ToString(), StringComparison.OrdinalIgnoreCase);

    private static bool HasRoutine(AgentFlowDefinition definition) => definition.Steps.Any(step => step.Kind == AgentStepKind.Routine);

    private static IReadOnlyList<AgentSpecialistCard> SpecialistsOf(BuilderAbilities abilities, IReadOnlyList<AgentToolDescriptor> functions) =>
    [
        .. abilities.Specialists
            .Select(specialist => (specialist, Fits: functions.Count(tool => specialist.Tools.Contains(tool.Name, StringComparer.Ordinal))))
            .Where(found => found.Fits > 0)
            .OrderByDescending(found => found.Fits)
            .Take(MostSpecialists)
            .Select(found => found.specialist),
    ];
}
