using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Everything one answer of the Builder starts from. The model reads short references (<c>house_1</c>, <c>flow_2</c>) in the place of the identifiers.</summary>
internal sealed record BuilderContext(Guid OrgId, string UserId, BuilderAbilities Abilities, BuilderPlaces Places, IReadOnlyList<AgentFlowView> Flows, AgentRequestState State, DateTime Now, string Purpose)
{
    // The oldest messages of a very long conversation are left out: what they decided is already in the draft.
    private const int MaxMessages = 20;

    private readonly Lazy<BuilderShortlist> _near = new(() => new BuilderShortlist(Abilities));

    /// <summary>The request the calls to the model are counted on.</summary>
    public Guid? Subject { get; init; }

    /// <summary>What the job was understood to need.</summary>
    public IReadOnlyList<string> Wanted { get; init; } = [];

    /// <summary>They asked for something to be done from now on, and not to change what is there.</summary>
    public bool WantsMore { get; init; }

    public BuilderRefs Refs { get; } = new(State, Flows, Abilities.Routines);

    public BuilderShortlist Near => _near.Value;

    /// <summary>The words of the person, the last ones after the others: the numbers and the days they wrote are only here.</summary>
    public string Said => string.Join('\n', State.Messages.Where(message => message.From == AgentRequestMessage.You).Select(message => message.Text));

    /// <summary>Who answers «you decide» is not asked the next thing: they have said how they want it to go.</summary>
    public bool MayAsk(AgentBuilderOptions limits) => !BuilderDelegation.IsGivenBy(State) && State.MayAsk(limits.MaxQuestions, limits.MaxDataQuestions);

    public object Conversation() =>
        State.Messages.Where(message => !message.IsNotForTheAi).TakeLast(MaxMessages).Select(message => new { from = message.From == AgentRequestMessage.You ? "person" : "casazen", text = Refs.WithoutContacts(message.Text) });

    /// <param name="withIds">The functions want the identifiers: a script and a flow are written with the references only.</param>
    public object KnownNames(bool withIds = false) => State.Names.Select((name, index) => new { @ref = Refs.Of(name), said = name.Words, name = name.Label, known = name.Id is not null, id = withIds ? name.Id : null });

    public string? WishOf(Understanding said) => Refs.InText(said.Wish) is { Length: > 0 } wish ? Refs.WithoutContacts(wish) : null;

    public object? Files() => State.Files.Count == 0 ? null : State.Files.Select(file => new { name = file.Name, content = file.Content });

    public object Place() => new
    {
        house = State.Place.PropertyId is { } house ? Places.HouseName(house) : null,
        flow = State.Place.FlowId is { } flow ? Refs.OfFlow(flow) : null,
    };

    public string Today() => string.Create(CultureInfo.InvariantCulture, $"{Now:yyyy-MM-dd dddd HH:mm}");
}

internal sealed partial class BuilderRefs
{
    private readonly Dictionary<string, AgentRequestName> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<AgentRequestName, string> _refs = [];
    private readonly Dictionary<string, AgentFlowView> _flows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BuilderRoutine> _routines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _contacts = new(StringComparer.Ordinal);

    public BuilderRefs(AgentRequestState state, IReadOnlyList<AgentFlowView> flows, IReadOnlyList<BuilderRoutine> routines)
    {
        foreach (var message in state.Messages.Where(message => message.From == AgentRequestMessage.You))
        {
            Learn(Email().Matches(message.Text), "email", AgentPromptPatterns.Email);
            Learn(Phone().Matches(message.Text), "phone", AgentPromptPatterns.Phone);
        }

        var names = state.Names;
        foreach (var name in names)
        {
            var reference = $"{WordOf(name.Kind)}_{names.TakeWhile(other => other != name).Count(other => other.Kind == name.Kind) + 1}";
            _names[reference] = name;
            _refs[name] = reference;
        }

        for (var i = 0; i < flows.Count; i++)
            _flows[$"flow_{i + 1}"] = flows[i];
        for (var i = 0; i < routines.Count; i++)
            _routines[$"routine_{i + 1}"] = routines[i];
    }

    public IReadOnlyDictionary<string, AgentFlowView> Flows => _flows;

    public IReadOnlyDictionary<string, BuilderRoutine> Routines => _routines;

    public string Of(AgentRequestName name) => _refs[name];

    public string? OfFlow(Guid id) => _flows.FirstOrDefault(flow => flow.Value.Flow.Id == id).Key;

    public AgentRequestName? Name(string? reference) => reference is null ? null : _names.GetValueOrDefault(reference.Trim());

    public AgentFlowView? Flow(string? reference) => reference is null ? null : _flows.GetValueOrDefault(reference.Trim());

    public BuilderRoutine? Routine(string? reference) => reference is null ? null : _routines.GetValueOrDefault(reference.Trim());

    /// <summary>The contacts the person wrote become references too: a function can be given the e-mail of a new guest, and the model never reads it.</summary>
    public string WithoutContacts(string text)
    {
        foreach (var (reference, value) in _contacts)
            text = text.Replace(value, reference, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    /// <summary>For a person: the names in the place of the references, and nothing of what stands for a value nobody can show.</summary>
    public string? InText(string? text) => text is null
        ? null
        : Gaps().Replace(Hidden().Replace(Reference().Replace(text, match => LabelOf(match.Value) ?? _contacts.GetValueOrDefault(match.Value, match.Value)), string.Empty), " ").Trim();

    /// <summary>The first of the real people and places a text speaks of, by its reference.</summary>
    public string? NamedIn(string? text) => text is null ? null : Reference().Matches(text).Select(match => match.Value).FirstOrDefault(_names.ContainsKey);

    /// <summary>For a script: the identifiers in the place of the references. <c>null</c> when it speaks of somebody CasaZen does not know.</summary>
    public string? InCode(string? code)
    {
        if (code is null)
            return null;

        // Between quotes it is meant as somebody, and nobody is called like that: the function would refuse it at every run.
        var unknown = Hidden().IsMatch(code) || QuotedReference().Matches(code).Any(match => Name(match.Groups[1].Value) is null);
        var written = Reference().Replace(code, match =>
        {
            // A contact written in the code would be there for everybody who reads the flow.
            unknown |= _contacts.ContainsKey(match.Value);
            if (Name(match.Value) is not { } name)
                return match.Value;
            unknown |= name.Id is null;
            return name.Id ?? string.Empty;
        });
        return unknown ? null : written;
    }

    /// <summary>For a function: identifiers and contacts in the place of the references. <c>null</c> when a value is one the model was not given.</summary>
    public JsonElement? InInput(JsonElement input)
    {
        var text = input.GetRawText();
        if (Hidden().IsMatch(text))
            return null;

        var unknown = false;
        var written = Reference().Replace(text, match =>
        {
            if (_contacts.TryGetValue(match.Value, out var contact))
                return contact;
            if (Name(match.Value) is not { } name)
                return match.Value;
            unknown |= name.Id is null;
            return name.Id ?? string.Empty;
        });
        return unknown ? null : JsonDocument.Parse(written).RootElement.Clone();
    }

    // What the shield would hide for good is what needs a reference: one rule decides for both.
    private void Learn(MatchCollection found, string word, string placeholder)
    {
        foreach (var value in found.Select(match => match.Value).Where(value => AgentPromptPatterns.Scrub(value) == placeholder && !_contacts.ContainsValue(value)))
            _contacts[$"{word}_{_contacts.Keys.Count(key => key.StartsWith(word, StringComparison.Ordinal)) + 1}"] = value;
    }

    private string? LabelOf(string reference) =>
        Name(reference)?.Label ?? (Flow(reference) is { } flow ? $"«{flow.Flow.Name}»" : Routine(reference) is { } routine ? $"«{routine.Name}»" : null);

    private static string WordOf(AgentRequestNameKind kind) => kind.ToString().ToLowerInvariant();

    [GeneratedRegex(@"\b(?:house|supplier|colleague|guest|owner|booking|flow|routine|email|phone)_\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    [GeneratedRegex(@"[""'`]((?:house|supplier|colleague|guest|owner|booking)_\d[\d_]*)[""'`]", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedReference();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9\-]{1,64}(?:\.[A-Za-z0-9\-]{2,64})+", RegexOptions.CultureInvariant)]
    internal static partial Regex Email();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:\+|00)?\d(?:[ .\-/()]{0,2}\d){6,14}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    internal static partial Regex Phone();

    [GeneratedRegex(@"\[(?:(?:ospite|fornitore|proprietario|persona|prenotazione)_\d{1,5}(?:_\d{1,5})?|email|tel|cf|iban|carta|documento|codice|omesso)\]", RegexOptions.CultureInvariant)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Gaps();
}

internal static class BuilderFlowText
{
    /// <summary>Without the members that say nothing: a flow is full of empty lists, and the model pays for every one of them.</summary>
    public static string Compact(object value) => Compact(JsonSerializer.SerializeToNode(value, AgentJson.Options))?.ToJsonString(AgentJson.Options) ?? "{}";

    private static JsonNode? Compact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject members:
                var kept = new JsonObject();
                foreach (var (name, value) in members)
                {
                    if (Compact(value) is { } said)
                        kept[name] = said;
                }

                return kept.Count == 0 ? null : kept;
            case JsonArray items:
                var left = items.Select(Compact).OfType<JsonNode>().ToArray();
                return left.Length == 0 ? null : new JsonArray(left);
            case JsonValue text when text.TryGetValue<string>(out var written) && written.Length == 0:
                return null;
            default:
                return node?.DeepClone();
        }
    }

    public static object Short(string reference, AgentFlowView view) => new
    {
        @ref = reference,
        name = view.Flow.Name,
        goal = view.Definition.Goal?.Text,
        on = view.Flow.Status == AgentFlowStatus.Active,
        starts = view.Definition.Triggers.Select(StartOf),
        functions = FunctionsOf(view.Definition),
    };

    /// <param name="withCode">The code of its scripts is long, and only who may change them needs it.</param>
    public static object Full(string reference, AgentFlowView view, BuilderPlaces places, bool withCode) => new
    {
        @ref = reference,
        name = view.Flow.Name,
        on = view.Flow.Status == AgentFlowStatus.Active,
        personMayChangeIt = view.CanEdit,
        goal = view.Definition.Goal,
        starts = view.Definition.Triggers,
        houses = view.Flow.PropertyIds?.Select(places.HouseName).OfType<string>(),
        maxAmount = view.Flow.MaxAmount,
        steps = Steps(view.Definition, view.Detail?.Scripts.ToDictionary(script => script.StepKey, script => (withCode ? script.Code : null, script.Explanation), StringComparer.Ordinal)),
        routine = view.Detail?.Routine?.Name,
        ask = view.Definition.Ask,
    };

    public static object Steps(AgentFlowDefinition definition, IReadOnlyDictionary<string, (string? Code, string Explanation)>? scripts) => definition.Steps.Select(step => new
    {
        step.Key,
        step.Kind,
        title = step.Name?.It,
        step.AgentName,
        step.After,
        step.When,
        step.Tools,
        step.Skills,
        step.Input,
        step.Message,
        step.Target,
        step.OnReject,
        explanation = scripts is not null && scripts.TryGetValue(step.Key, out var script) ? script.Explanation : null,
        code = scripts is not null && scripts.TryGetValue(step.Key, out var written) ? written.Code : null,
    });

    public static string StartOf(AgentFlowTrigger trigger) => trigger.Kind switch
    {
        AgentTriggerKind.Event => trigger.Event ?? string.Empty,
        AgentTriggerKind.Schedule => $"schedule {trigger.Time} {string.Join(',', trigger.Days)}".Trim(),
        _ => trigger.Kind.ToString().ToLowerInvariant(),
    };

    public static IReadOnlyList<string> FunctionsOf(AgentFlowDefinition definition) => [.. definition.Steps.SelectMany(step => step.Tools).Distinct(StringComparer.Ordinal)];
}
