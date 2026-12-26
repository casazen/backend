using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Routines.Services;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Agents.Services.Builder;

public enum BuilderBlock
{
    Plan,
    Permission,
}

public sealed record BuilderBlocked(AgentToolDescriptor Tool, BuilderBlock Why);

/// <summary>How the app calls a function and what it says of it, in all its languages: the words a person would use for it.</summary>
public sealed record BuilderToolWords(string Title, string Detail);

public sealed record BuilderRoutine(Guid Id, string Name, string Event, bool IsActive);

public enum BuilderReadyOrigin
{
    /// <summary>One of the ready flows people choose from the list.</summary>
    Template,

    /// <summary>One of <see cref="BuilderRecipes"/>, known to the Builder only.</summary>
    Recipe,

    /// <summary>What this organization accepted for a request like this one.</summary>
    Experience,
}

/// <summary>A flow that this person could switch on as it is.</summary>
public sealed record BuilderReadyFlow(string Key, string Name, string Description, AgentFlowDefinition Definition, IReadOnlyList<AgentScriptDraft> Scripts)
{
    public BuilderReadyOrigin Origin { get; init; }

    public IReadOnlyList<AgentRoutineDraft> Routines { get; init; } = [];

    /// <summary>How else people ask for it: only the search reads it.</summary>
    public string Asked { get; init; } = string.Empty;

    /// <summary>What the organization accepted and that did its work many times: it comes before the others.</summary>
    public bool Works { get; init; }

    /// <summary>The organization said no to it more than once, or stopped it: it comes after the others, and is never written as it is.</summary>
    public bool IsLowered { get; init; }

    /// <summary>The flow an experience is about.</summary>
    public Guid? FlowId { get; init; }

    public bool IsForPeople => Origin == BuilderReadyOrigin.Template;
}

/// <summary>What the Builder may use for one person today. All of it comes from the code that is registered, the flags, the plan and the permissions: there is no list to keep up to date.</summary>
public sealed record BuilderAbilities(AgentReach Reach, AgentOrgSettings Rules, AgentFlowVocabulary Vocabulary)
{
    public bool HasAi { get; init; }

    public IReadOnlyList<AgentToolDescriptor> Tools { get; init; } = [];

    /// <summary>What CasaZen can do and this person cannot: the honest answer names the reason instead of saying that it does not exist.</summary>
    public IReadOnlyList<BuilderBlocked> Blocked { get; init; } = [];

    public IReadOnlySet<AgentStepKind> Kinds { get; init; } = new HashSet<AgentStepKind>();

    public IReadOnlyDictionary<AgentStepKind, IReadOnlyList<AgentStepTarget>> Targets { get; init; } = new Dictionary<AgentStepKind, IReadOnlyList<AgentStepTarget>>();

    public IReadOnlyList<AgentSkill> Skills { get; init; } = [];

    public IReadOnlyList<AgentSpecialistCard> Specialists { get; init; } = [];

    public IReadOnlyList<BuilderReadyFlow> Ready { get; init; } = [];

    /// <summary>What the Builder was taught, without the cards that lead to something this person cannot have.</summary>
    public IReadOnlyList<KnowledgeCard> Cards { get; init; } = [];

    /// <summary>The Builder uses its recipes, its cards and what it learned from the organization.</summary>
    public bool HasSkill { get; init; }

    /// <summary>How the flows this organization accepted were corrected and refused before.</summary>
    public IReadOnlyList<BuilderLearned> Learned { get; init; } = [];

    internal IReadOnlyList<BuilderAnswered> Answered { get; init; } = [];

    /// <summary>The solutions this organization does not want.</summary>
    internal IReadOnlyList<BuilderSolution> Lowered { get; init; } = [];

    /// <summary>Another service can start a flow by calling CasaZen.</summary>
    public bool TakesCalls { get; init; }

    /// <summary><c>null</c> when this person cannot make a routine.</summary>
    public RoutineProposalAbilities? Routine { get; init; }

    /// <summary>A step can wait for a routine only if something here runs it: otherwise a routine is a whole flow by itself.</summary>
    public bool RoutineAmongSteps { get; init; }

    public IReadOnlyList<BuilderRoutine> Routines { get; init; } = [];

    public IReadOnlyList<AgentPage> Pages { get; init; } = [];

    public IReadOnlyDictionary<string, BuilderToolWords> Words { get; init; } = new Dictionary<string, BuilderToolWords>();

    public AgentToolDescriptor? Find(string? name) => Tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));
}

public sealed class BuilderCatalog(
    AppDbContext db,
    IAgentToolCatalog catalog,
    IAgentSkillCatalog skills,
    IAgentSpecialists specialists,
    IAgentFlowTemplates templates,
    AgentVocabulary vocabulary,
    IAgentAccess access,
    IAgentReachReader reaches,
    IAgentSettingsService settings,
    IEnumerable<IAgentStepExecutor> executors,
    IEnumerable<IAgentStepTargets> targets,
    IEnumerable<IAgentScriptAnalyzer> analyzers,
    IEnumerable<AgentTextSource> texts,
    IFeatureFlags featureFlags,
    IConfiguration configuration)
{
    private const string RoutinePermission = "property.write";
    private const int MaxRoutines = 50;

    private static readonly CultureInfo[] Languages = [CultureInfo.GetCultureInfo("it"), CultureInfo.GetCultureInfo("en")];

    public async Task<BuilderAbilities> LoadAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var reach = await reaches.ReachAsync(orgId, userId, ct) ?? throw AgentErrors.NoAccess();
        var names = vocabulary.Current();
        var modules = (await CommercialModuleAccess.ResolveAsync(db, orgId, configuration, ct)).Modules;
        var hasAi = modules.Contains(CommercialAddon.Ai, StringComparer.Ordinal);

        var allowed = new Dictionary<string, bool>(StringComparer.Ordinal);
        async Task<bool> CanAsync(string permission) =>
            allowed.TryGetValue(permission, out var known) ? known : allowed[permission] = await access.CanAsync(orgId, userId, permission, null, ct);

        var tools = new List<AgentToolDescriptor>();
        var blocked = new List<BuilderBlocked>();
        foreach (var descriptor in catalog.All.Where(tool => names.Tools.Contains(tool.Name)))
        {
            if (!hasAi || (catalog.Find(descriptor.Name) is IAgentToolModule { Module: var module } && !modules.Contains(module, StringComparer.Ordinal)))
                blocked.Add(new BuilderBlocked(descriptor, BuilderBlock.Plan));
            else if (!await CanAsync(descriptor.Permission))
                blocked.Add(new BuilderBlocked(descriptor, BuilderBlock.Permission));
            else
                tools.Add(descriptor);
        }

        var pages = new List<AgentPage>();
        foreach (var page in AgentPages.All)
        {
            if ((page.AdministratorsOnly && !reach.IsAdministrator) || (page.AnyFlag.Count > 0 && !page.AnyFlag.Any(featureFlags.IsOn)))
                continue;
            var opens = true;
            foreach (var permission in page.Permissions)
                opens = opens && await CanAsync(permission);
            if (opens)
                pages.Add(page);
        }

        var runs = executors.Select(executor => executor.Kind).ToHashSet();
        var byKind = new Dictionary<AgentStepKind, IReadOnlyList<AgentStepTarget>>();
        foreach (var group in targets.Where(source => runs.Contains(source.Kind) && IsOn(source.Kind)).GroupBy(source => source.Kind))
        {
            var found = new List<AgentStepTarget>();
            foreach (var source in group)
                found.AddRange(await source.ListAsync(orgId, userId, ct));
            if (found.Count > 0)
                byKind[group.Key] = found;
        }

        var makesRoutines = featureFlags.IsOn(FeatureFlags.Routines) && reach.PropertyIds is null && await CanAsync(RoutinePermission);
        var kinds = byKind.Keys.ToHashSet();
        if (makesRoutines)
            kinds.Add(AgentStepKind.Routine);
        if (runs.Contains(AgentStepKind.Confirm))
            kinds.Add(AgentStepKind.Confirm);
        if (runs.Contains(AgentStepKind.Check) && names.Checks.Count > 0)
            kinds.Add(AgentStepKind.Check);
        if (runs.Contains(AgentStepKind.Agent) && tools.Count > 0)
            kinds.Add(AgentStepKind.Agent);
        if (runs.Contains(AgentStepKind.Script) && IsOn(AgentStepKind.Script) && analyzers.Any())
            kinds.Add(AgentStepKind.Script);

        var abilities = new BuilderAbilities(reach, await settings.GetAsync(orgId, ct), names)
        {
            HasAi = hasAi,
            Tools = tools,
            Blocked = blocked,
            Kinds = kinds,
            Targets = byKind,
            Skills = [.. skills.Names.Order(StringComparer.Ordinal).Select(skills.Find).OfType<AgentSkill>()],
            Specialists = kinds.Contains(AgentStepKind.Agent) ? [.. specialists.All.Where(specialist => specialist.UsesAi && tools.Exists(tool => specialist.Tools.Contains(tool.Name)))] : [],
            Ready = ReadyFlows(names, kinds, tools),
            TakesCalls = featureFlags.IsOn(FeatureFlags.AgentWebhooks),
            Routine = makesRoutines ? RoutineProposalService.AbilitiesOf(featureFlags) : null,
            RoutineAmongSteps = runs.Contains(AgentStepKind.Routine),
            Routines = makesRoutines ? await RoutinesAsync(orgId, ct) : [],
            Pages = pages,
            Words = WordsOf(tools.Concat(blocked.Select(item => item.Tool)), texts),
        };
        return featureFlags.IsOn(FeatureFlags.AgentBuilderSkill) ? WithRecipes(abilities, AgentBuilderTexts.IsItalian ? "it" : "en") : abilities;
    }

    internal static BuilderAbilities WithRecipes(BuilderAbilities abilities, string language, IReadOnlyList<KnowledgeCard>? cards = null)
    {
        var there = abilities.Tools.Select(tool => tool.Name).Concat(abilities.Targets.Values.SelectMany(targets => targets.Select(target => target.Target))).ToHashSet(StringComparer.Ordinal);
        return abilities with
        {
            HasSkill = true,
            Ready = [.. abilities.Ready, .. BuilderRecipes.Of(abilities, language)],
            Cards = [.. (cards ?? KnowledgeLibrary.Cards).Where(card => card.Uses.All(there.Contains))],
        };
    }

    internal static IReadOnlyDictionary<string, BuilderToolWords> WordsOf(IEnumerable<AgentToolDescriptor> tools, IEnumerable<AgentTextSource> texts)
    {
        string In(string key) => string.Join(' ', Languages.SelectMany(language => texts.Select(source => source.Find(key, language))).OfType<string>().Distinct(StringComparer.Ordinal));
        return tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, name => new BuilderToolWords(In($"AgentTool{AgentTextKeys.Pascal(name)}"), In($"AgentTool{AgentTextKeys.Pascal(name)}Detail")), StringComparer.Ordinal);
    }

    // A ready flow with one function this person cannot use would only end in a no.
    private List<BuilderReadyFlow> ReadyFlows(AgentFlowVocabulary names, HashSet<AgentStepKind> kinds, List<AgentToolDescriptor> tools)
    {
        var allowed = tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var ready = new List<BuilderReadyFlow>();
        foreach (var template in templates.All.Where(template => template.Flags.All(featureFlags.IsOn)))
        {
            var scripts = templates.ScriptsOf(template.Key, language);
            if (templates.DefinitionOf(template.Key, language, null) is { } written
                && WithFunctions(written, scripts) is var definition
                && definition.Steps.All(step => kinds.Contains(step.Kind) && step.Tools.All(allowed.Contains))
                && AgentFlowDefinitionValidator.Validate(definition, names).Count == 0)
            {
                ready.Add(new BuilderReadyFlow(template.Key, language == "en" ? template.Name.En : template.Name.It, language == "en" ? template.Description.En : template.Description.It, definition, scripts));
            }
        }

        return ready;
    }

    // What a script calls is written next to its code: on the step it is found by the limits, by the search of the flows and by the conflicts, as for a script of the Builder.
    internal static AgentFlowDefinition WithFunctions(AgentFlowDefinition definition, IReadOnlyList<AgentScriptDraft> scripts) => scripts.Count == 0
        ? definition
        : definition with { Steps = [.. definition.Steps.Select(step => scripts.FirstOrDefault(script => script.StepKey == step.Key) is { } script ? step with { Tools = script.AllowedFunctions } : step)] };

    private bool IsOn(AgentStepKind kind) => kind switch
    {
        AgentStepKind.Script => featureFlags.IsOn(FeatureFlags.AgentScripts),
        AgentStepKind.Webhook => featureFlags.IsOn(FeatureFlags.AgentWebhooks),
        AgentStepKind.Browser => featureFlags.IsOn(FeatureFlags.AgentBrowser),
        _ => true,
    };

    private async Task<IReadOnlyList<BuilderRoutine>> RoutinesAsync(Guid orgId, CancellationToken ct)
    {
        // A routine works in one flow at a time: the ones another flow already starts cannot be taken.
        var rows = await db.Routines.AsNoTracking().Where(routine => routine.OrgId == orgId && routine.AgentFlowId == null).OrderBy(routine => routine.Name).Take(MaxRoutines)
            .Select(routine => new { routine.Id, routine.Name, routine.EventType, routine.Active }).ToListAsync(ct);
        return [.. rows.Select(row => new BuilderRoutine(row.Id, row.Name, AgentVocabulary.NameOf(row.EventType), row.Active))];
    }
}

/// <summary>The addresses of other services an administrator confirmed. The model reads the host only: the address and its secret never leave the database.</summary>
public sealed class WebhookStepTargets(AppDbContext db) : IAgentStepTargets
{
    public AgentStepKind Kind => AgentStepKind.Webhook;

    public async Task<IReadOnlyList<AgentStepTarget>> ListAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var rows = await db.AgentWebhookTargets.AsNoTracking()
            .Where(target => target.OrgId == orgId && target.Status == AgentWebhookTargetStatus.Confirmed && target.RevokedAt == null)
            .OrderBy(target => target.Host)
            .Select(target => new { target.Key, target.Host })
            .ToListAsync(ct);
        return [.. rows.Select(row => new AgentStepTarget(row.Key, $"calls the service at {row.Host}, whose address was already confirmed"))];
    }
}
