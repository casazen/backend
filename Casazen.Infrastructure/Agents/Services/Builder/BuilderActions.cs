using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Tools;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What comes out of the work done now: an answer of the model still to be read, a question for the person, or the AI that did not answer.</summary>
internal sealed record BuilderWork(AgentRequestState State, ActionAnswer? Answer = null, BuilderFailure Failure = BuilderFailure.None)
{
    /// <summary>It cannot go on, and the code already knows why.</summary>
    public AgentRequestGap? Gap { get; init; }

    /// <summary>The words did not come: what was read is on this page. Or what was refused is set right there, and <see cref="Why"/> says what.</summary>
    public string? SeeAt { get; init; }

    public string? Why { get; init; }

    public bool WaitsForThePerson => State.Question is not null;
}

/// <summary>
/// Does something now, once, with the same functions the flows use and through the same doors. The reads run by themselves; every write is tried first with no effect, shown, and
/// done only after the yes of the person. The AI chooses the function: what that function still needs is asked, read and put in its place by the code.
/// </summary>
public sealed partial class BuilderActions(IAgentToolRunner runner, IAgentToolCatalog catalog, IAgentTextRenderer texts, BuilderModel model, BuilderNeeds needs, IOptions<AgentBuilderOptions> options)
{
    private const int MaxTurns = 12;
    private const int MaxInvalid = 2;
    private const int MaxQuestionLength = 300;
    private const int MaxResultLength = 12_000;
    private const int MaxOldResultLength = 3_000;
    private const int WholeResults = 2;
    private const string CallPrefix = "call_";

    private static readonly string Currency = new AgentFlowLimits().Currency;
    private static readonly IReadOnlyDictionary<string, string> NoFacts = new Dictionary<string, string>();

    internal async Task<BuilderWork> GoOnAsync(BuilderContext context, Guid requestId, string? wish, CancellationToken ct)
    {
        var state = context.State;
        var words = $"{context.Said}\n{wish}";
        var near = context.Near.Functions(words);
        var invalid = 0;
        var isAnswered = false;
        var isTold = false;
        var corrected = false;
        string? correction = null;
        (AgentToolDescriptor Tool, JsonElement Input)? half = null;
        for (var call = 0; call <= options.Value.MaxToolCalls && invalid <= MaxInvalid; call++)
        {
            // The last time it is offered no function: it has to say something with what it knows.
            var needed = Needed(state);
            var given = Given(context with { State = state }, needed, near);

            // Written at every call: a function that has just said what it needs may be the reason to ask one more question.
            var now = context with { State = state };
            var mayAsk = !isAnswered && now.MayAsk(options.Value);
            var system = BuilderPrompts.Act(now, given, needed, words, mayAsk) + correction;
            correction = null;
            var looked = state.Form is null && state.Turns.Count > 0 && IsOnlyALook(context, state);
            var reply = await model.DecideAsync(
                new BuilderCall(context, BuilderSchemas.Action, system, Messages(context, state, wish))
                {
                    Tools = call == options.Value.MaxToolCalls ? [] : given,
                    Round = call + 1,
                    PlainWords = looked ? AgentPlainWords.Any : mayAsk ? AgentPlainWords.Questions : AgentPlainWords.None,
                },
                ct);
            if (reply is { Kind: AgentModelReplyKind.Text, Text: { } plain })
                reply = reply with { Kind = AgentModelReplyKind.Structured, Arguments = InWords(plain, context.Said, looked) };
            if (reply is { Kind: AgentModelReplyKind.Structured, Arguments: { } json } && BuilderModel.ReadAnswer<ActionAnswer>(json) is { } answer)
            {
                BuilderTrace.Current?.Wrote("act", answer);
                if (answer.Status == ActionAnswer.Other && state.Form is null)
                {
                    invalid++;
                    continue;
                }

                // A model can say "done" before the first call, after a read or after a refused preview.
                // Only a successful write can support that claim. Never manufacture a turn to prompt a retry.
                if (answer.Status == ActionAnswer.Done && state.Form is null && MissingEvidence(context, state) is { } unverified)
                {
                    if (corrected || call == options.Value.MaxToolCalls)
                        return new BuilderWork(state, Failure: BuilderFailure.Unusable);

                    corrected = true;
                    correction = $"\nNo successful result for {unverified}. Call the function needed for the request, or use ask, page or cannot. Do not claim success.";
                    invalid++;
                    continue;
                }

                // They asked what is there and it was read: the answer is what was found, and asking for what is missing would turn a question into another job.
                if (answer.Status == ActionAnswer.Ask && state.Form is null && (state.Turns.Count > 0 || context.Places.Houses.Count == 1) && IsOnlyALook(context, state))
                {
                    if (mayAsk)
                    {
                        isAnswered = true;
                        invalid++;
                        state = ToldToAnswer(state);
                        continue;
                    }

                    if (state.SeenAt is { } page)
                        return new BuilderWork(state) { SeeAt = page };
                }

                // «Vuoi che applichi il nuovo prezzo?», «Tutto marzo o un periodo preciso?» to who wrote «i prezzi di marzo»: what writes shows what changes and asks for the yes
                // by itself, with the values that will really be used. After the read that prepares it the code goes on to the write; otherwise the model is told, once, to go on.
                if (answer.Status == ActionAnswer.Ask && state.Form is null && answer.Question is { } sure && !IsOnlyALook(context, state))
                {
                    var onlyAYes = BuilderSpareQuestions.AsksOnlyForAYes(sure);
                    if (onlyAYes && half is { } read && read.Tool.Prepares is { } next && !state.Functions.Contains(next.Tool, StringComparer.Ordinal) && context.Abilities.Find(next.Tool) is not null
                        && state.Turns is [.., var last] && last.Tool == read.Tool.Name)
                    {
                        half = null;
                        var (went, asking) = await CallAsync(
                            context, requestId, state with { Functions = [.. state.Functions, next.Tool], Turns = [.. state.Turns.SkipLast(1)] }, read.Tool, read.Input, null, ct);
                        if (asking is not null)
                            return asking;

                        state = went;
                        invalid++;
                        continue;
                    }

                    if (!isTold && (onlyAYes || BuilderSpareQuestions.IsAnsweredByTheirWords(sure, context.Said)) && NextOf(state, given, near) is { } going)
                    {
                        isTold = true;
                        invalid++;
                        state = With(state, going, AgentJson.Empty, AgentJson.ToElement(new
                        {
                            error = $"not called yet. The person already said this: take their words as they are written and call {going} now. What changes is shown to them, and their yes is asked, before anything is written",
                        }));
                        continue;
                    }
                }

                // «Chi pulisce prima dei prossimi arrivi?» from who has several houses and names none: they ask about all of them, and what reads them all was not called yet.
                if (answer.Status == ActionAnswer.Ask && !isTold && state.Form is null && state.Turns.Count == 0 && IsOnlyALook(context, state) && ForEveryHouse(context, state, answer.Question) is { } whole)
                {
                    isTold = true;
                    invalid++;
                    state = With(state, whole, AgentJson.Empty, AgentJson.ToElement(new { error = "not called yet. The person named no house: they ask about all of them. Call it now with no house, then answer" }));
                    continue;
                }

                // «Per quale casa?» to who has only one.
                if (answer.Status == ActionAnswer.Ask && !isTold && state.Form is null && context.Places.Houses is [var only] && SpeaksOf(context, state, only) && IsAboutAHouse(context, answer.Question)
                    && (NextOf(state, given, near) ?? state.Functions.Concat(state.Turns.Select(turn => turn.Tool)).LastOrDefault()) is { } theirs)
                {
                    isTold = true;
                    invalid++;
                    state = With(state, theirs, AgentJson.Empty, AgentJson.ToElement(new { error = $"not called yet. The person has one house, {only.Label}: it is that one. Go on without asking" }));
                    continue;
                }

                // «In quale sezione della guida lo metto?»: every section says what it holds, and what is written there is shown before the yes.
                if (answer.Status == ActionAnswer.Ask && !isTold && state.Form is null && answer.Question is { } which && WhichSection().IsMatch(which.Text)
                    && Needed(state).Contains(GuideSaveSectionTool.Name) && context.Abilities.Find(GuideSaveSectionTool.Name) is not null)
                {
                    isTold = true;
                    invalid++;
                    state = With(state, GuideSaveSectionTool.Name, AgentJson.Empty, AgentJson.ToElement(new { error = "not called yet. Choose the section yourself: the one whose «ask» fits what the person said. Call it now" }));
                    continue;
                }

                // «Entro quando devo comunicare gli ospiti?» was given up on without opening the guide, where the answer is.
                if (answer.Status == ActionAnswer.Cannot && IsForTheGuide(state) && IsOnlyALook(context, state) && state.Turns.All(turn => turn.Tool != BuilderPrompts.Guide) && context.Abilities.Find(BuilderPrompts.Guide) is { } guide)
                {
                    var question = AgentJson.ToElement(new { question = context.Said.Length > MaxQuestionLength ? context.Said[..MaxQuestionLength] : context.Said, language = AQuestion().Match(FirstWordsOf(state)).Groups["english"].Success ? "en" : "it" });
                    (state, _) = await CallAsync(context, requestId, state, guide, question, null, ct);
                    continue;
                }

                // «I prezzi consigliati non sono disponibili», with the function that gives them right there.
                if (answer.Status == ActionAnswer.Cannot && !isTold && Within(context, state, answer) is { Count: > 0 } there)
                {
                    isTold = true;
                    invalid++;
                    state = With(state, there[0], AgentJson.Empty, AgentJson.ToElement(new { error = $"not called yet, and it is there. Use {string.Join(" and ", there)} now, or ask the person for what is missing" })) with
                    {
                        Functions = [.. state.Functions.Union(there, StringComparer.Ordinal)],
                    };
                    continue;
                }

                if (answer.Status != ActionAnswer.Need)
                    return new BuilderWork(state, answer);

                var names = (answer.Functions ?? []).Select(name => BuilderPlanRepair.Known(name, context.Abilities.Vocabulary.Tools)).ToList();
                var asked = names.Where(name => context.Abilities.Find(name) is not null && !given.Any(tool => tool.Name == name)).ToList();
                if (asked.Count == 0 && names.Find(name => context.Abilities.Find(name) is null) is { } missing)
                    return new BuilderWork(state, answer with { Status = ActionAnswer.Cannot, Lacking = answer.Lacking ?? new SaidLack(null, null, null, missing) });

                // Asking again for what it was already given would go on for ever: what stops it is most often an id it has not read yet.
                if (asked.Count == 0)
                {
                    invalid++;
                    if (!isTold && names.Select(context.Abilities.Find).FirstOrDefault(tool => tool is not null) is { } wanted)
                    {
                        isTold = true;
                        state = ToldItIsThere(context, state, given, wanted);
                        continue;
                    }
                }

                state = state with { Functions = [.. state.Functions.Union(asked, StringComparer.Ordinal)] };
                continue;
            }

            if (reply is { Kind: AgentModelReplyKind.ToolCall, ToolName: { } called, Arguments: { } passed })
                BuilderTrace.Current?.Wrote("act", new { tool = called, arguments = passed });
            if (reply is not { Kind: AgentModelReplyKind.ToolCall, ToolName: { } name, Arguments: { } arguments } || context.Abilities.Find(name) is not { } tool)
            {
                if (BuilderModel.FailureOf(reply) is var failure and not BuilderFailure.Unusable)
                    return new BuilderWork(state, Failure: failure);

                // It was already corrected once inside this call: after another one like this it would only go on spending.
                invalid += MaxInvalid;
                continue;
            }

            if (InputOf(context, arguments, state.Form is { } form && form.Tool == name ? form : null) is not { } input)
            {
                state = With(state, name, arguments, AgentJson.ToElement(new { error = "a value is hidden or is not one of the known ones: ask the person" }));
                invalid++;
                continue;
            }

            if (tool.AsksForData)
                input = BuilderDays.Ahead(input, context.Said, RomeCalendar.DateInRome(context.Now));
            // Nights that are all behind cannot be changed any more: who asks for them means the ones that come.
            if (tool.Prepares is not null || tool.Effect != AgentToolEffect.Read)
                input = BuilderDays.PeriodAhead(input, context.Said, RomeCalendar.DateInRome(context.Now));

            var (after, work) = await CallAsync(context, requestId, state, tool, input, arguments, ct);
            if (work is not null)
                return work;

            state = after;
            half = tool.Prepares is null ? null : (tool, input);
            if (tool.Effect != AgentToolEffect.Read)
                invalid++;
        }

        return state is { Form: null, SeenAt: { } seen } && IsOnlyALook(context, state) ? new BuilderWork(state) { SeeAt = seen } : new BuilderWork(state, Failure: BuilderFailure.Unusable);
    }

    /// <summary>Goes on with the function that was asking, with what the person just gave. The AI is called only when the function answers something else than what it needs.</summary>
    internal async Task<BuilderWork> FillAsync(BuilderContext context, Guid requestId, JsonElement values, CancellationToken ct)
    {
        var state = context.State;
        var form = state.Form!;
        if (context.Abilities.Find(form.Tool) is not { } tool)
            return new BuilderWork(state) { Gap = new AgentRequestGap(AgentBuilderTexts.Of("GapPermissionTitle"), AgentBuilderTexts.Of("GapPermissionDetail"), null) };

        var input = AgentToolInput.With(form.Input, values);
        if (!AgentJsonSchema.Parse(tool.InputSchema).IsValid(input))
            return AskFor(context, state, tool.Name, form.Input, form.Need!, AgentBuilderTexts.Of("DataNotAccepted"));

        var (after, work) = await CallAsync(context, requestId, state, tool, input, null, ct);
        return work ?? await GoOnAsync(context with { State = after }, requestId, null, ct);
    }

    /// <summary>The same question again, with the reason the answer cannot be used, or with the houses it can mean.</summary>
    internal BuilderWork AskAgain(BuilderContext context, BuilderReading reading)
    {
        var form = context.State.Form!;
        var need = form.Need!;
        if (reading.Among.Count > 0)
            need = need with { Question = reading.Problem!, Choices = [.. reading.Among.Select(house => new AgentToolNeedChoice(house.Label, AgentJson.ToElement(new Dictionary<string, string?> { [need.Argument] = house.Id })))] };
        return AskFor(context, context.State, form.Tool, form.Input, need, reading.Among.Count > 0 ? null : reading.Problem);
    }

    /// <summary>One call of a function. When it needs a value the conversation already says it is called again with it, and when nobody said it the person is asked.</summary>
    /// <param name="written">The input as the AI wrote it, or <c>null</c> when it was the code.</param>
    /// <returns>What is for the person, or nothing when the AI has to read the answer and go on.</returns>
    private async Task<(AgentRequestState State, BuilderWork? Work)> CallAsync(
        BuilderContext context, Guid requestId, AgentRequestState state, AgentToolDescriptor tool, JsonElement input, JsonElement? written, CancellationToken ct)
    {
        for (var call = 0; ; call++)
        {
            var isRead = tool.Effect == AgentToolEffect.Read;
            var result = await runner.RunAsync(tool.Name, CallOf(context, AgentRequestAction.KeyOf(requestId, isRead ? state.Actions : state.Actions + 1), input, dryRun: !isRead), LimitsOf(context), ct);
            if (needs.Of(tool, result) is { } need)
            {
                var given = need.Input ?? input;
                var write = WriteThatAsks(context, state, tool, given);
                var known = BuilderForm.KnownFor(need, given, state.Names, context.Places.Houses);
                if ((write is not null || known is not null) && call < options.Value.MaxToolCalls)
                {
                    tool = write ?? tool;
                    input = known is { } values ? AgentToolInput.With(given, values) : given;
                    written = null;
                    continue;
                }

                state = With(state, tool.Name, written ?? WithoutContacts(input), ResultOf(result));
                return (state, AskFor(context, state, tool.Name, given, need, problem: null));
            }

            if (isRead && PreparedBy(context, state, tool, result, input) is { } prepared && call < options.Value.MaxToolCalls)
            {
                state = With(state, tool.Name, written ?? WithoutContacts(input), ResultOf(result));
                (tool, input) = prepared;
                written = null;
                continue;
            }

            if (isRead || result.Outcome is not (AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation))
            {
                // A read that has answered needs nothing more: what is left is to tell it.
                var answered = With(state, tool.Name, written ?? WithoutContacts(input), ResultOf(result));
                // Only the person can lift this refusal, and on a page: they are told why and sent there, and the AI is not asked what to make of it.
                if (result.Outcome == AgentStepOutcome.Rejected && result.Evidence?.FirstOrDefault(proof => proof.Kind == AgentEvidence.SetRightAt) is { } place)
                    return (answered, new BuilderWork(answered) { SeeAt = place.Reference, Why = texts.Refusal(result.ReasonCode) });
                if (isRead && result.Outcome == AgentStepOutcome.Ok)
                    answered = answered with { SeenAt = PageOf(result) ?? answered.SeenAt, Form = state.Form?.Tool == tool.Name ? null : answered.Form };
                return (answered, null);
            }

            if (state.Form is { } form && form.Tool == tool.Name)
            {
                var asking = AgentJson.ToElement(new { outcome = AgentStepOutcome.NeedsConfirmation, note = "nothing is done yet: CasaZen is asking for the yes" });
                state = With(state with { Form = form with { Input = input, Need = null } }, tool.Name, written ?? WithoutContacts(input), asking);
            }

            return (state, new BuilderWork(Ask(context, requestId, state, tool, input, written ?? WithoutContacts(input), result)));
        }
    }

    private BuilderWork AskFor(BuilderContext context, AgentRequestState state, string tool, JsonElement given, AgentToolNeed need, string? problem)
    {
        state = state with { Form = new AgentRequestForm(tool, given, need with { Input = null }) };
        if (!(context with { State = state }).MayAsk(options.Value))
            return new BuilderWork(state) { Gap = new AgentRequestGap(AgentBuilderTexts.Of("GapDataTitle"), AgentBuilderTexts.Of("GapDataDetail"), null) };

        BuilderQuestionStages.Asked(BuilderQuestionStages.Function);
        return new BuilderWork(state.CountingAQuestion().Asking(BuilderForm.QuestionFor(need, context.Places, problem)));
    }

    // A read that only prepares a write of the job asks for a part of what the write asks: the write asks for all of it, and the AI does not have to pass from one to the other.
    private static AgentToolDescriptor? WriteThatAsks(BuilderContext context, AgentRequestState state, AgentToolDescriptor tool, JsonElement given) =>
        tool is { AsksForData: true, Effect: AgentToolEffect.Read }
            ? state.Functions.Select(context.Abilities.Find).OfType<AgentToolDescriptor>().FirstOrDefault(write =>
                write is { AsksForData: true, Effect: not AgentToolEffect.Read } && BuilderNeeds.Properties(write) is { } properties && given.EnumerateObject().All(member => properties.TryGetProperty(member.Name, out _)))
            : null;

    // The person wants it done and its first half is ready: the second one has the same values, and it is the one that shows them and asks for the yes.
    private static (AgentToolDescriptor Tool, JsonElement Input)? PreparedBy(BuilderContext context, AgentRequestState state, AgentToolDescriptor tool, AgentToolResult result, JsonElement input)
    {
        if (tool.Prepares is not { } next || result.Outcome != AgentStepOutcome.Ok || result.ReasonCode != next.When || !state.Functions.Contains(next.Tool, StringComparer.Ordinal)
            || context.Abilities.Find(next.Tool) is not { } write)
        {
            return null;
        }

        if (next.Carries is { } member)
        {
            if (result.Output is not { ValueKind: JsonValueKind.Object } output || !output.TryGetProperty(member, out var carried))
                return null;
            input = AgentToolInput.With(input, new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [member] = carried });
        }

        return AgentJsonSchema.Parse(write.InputSchema).IsValid(input) ? (write, input) : null;
    }

    // «Ecco le tre prenotazioni. Vuoi vederle?» has answered, «Per quante persone?» has not.
    private static List<string> Within(BuilderContext context, AgentRequestState state, ActionAnswer answer)
    {
        var card = context.Near.Cards(context.Said) is [{ Outcome: AgentRequestOutcomes.Action } nearest, ..] ? nearest.Uses : [];
        var named = answer.Lacking?.Function is { Length: > 0 } function ? [BuilderPlanRepair.Known(function, context.Abilities.Vocabulary.Tools)] : Array.Empty<string>();
        return card.Concat(named).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } functions
            && functions.TrueForAll(name => context.Abilities.Find(name) is not null && state.Turns.All(turn => turn.Tool != name))
                ? functions
                : [];
    }

    /// <summary>They ask how something is done or by when: it is written in the guide, and it is not a function that is missing.</summary>
    internal static bool IsForTheGuide(AgentRequestState state) => AQuestion().IsMatch(FirstWordsOf(state));

    private static string FirstWordsOf(AgentRequestState state) => state.Messages.First(message => message.From == AgentRequestMessage.You).Text;

    [GeneratedRegex(@"\A\W*(?:come (?:si (?:fa|crea|usa)|faccio|posso|creo|funziona)|dove (?:trovo|si trova)|entro quando|entro quanto|quanto tempo (?:ho|abbiamo)|(?<english>how (?:do|can|to|does)|by when|how long do (?:i|we) have|when do (?:i|we) have to))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AQuestion();

    internal static JsonElement InWords(string plain, string wrote, bool looked) =>
        AgentAnswer.QuestionAtTheStart(plain) is { } question && !IsTheirOwn(question, plain, wrote) && !(looked && TellsWhatItFound(question, plain))
            ? AgentJson.ToElement(new { status = ActionAnswer.Ask, question = new { text = plain } })
            : AgentJson.ToElement(new { status = ActionAnswer.Done, text = plain });

    [GeneratedRegex(@"\b(?:sections?|sezion[ei])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WhichSection();

    // «Cerchi le pulizie di domani? Eccole: …», after it read them: it says how it took the request and goes on with what it found. After «quale prenotazione?», or
    // «intendi Casa Navigli o Casa Brera?», the same list is what to choose from.
    private static bool TellsWhatItFound(string question, string plain) => !AsksForSomething().IsMatch(question) && WhatWasFound().IsMatch(plain, question.Length);

    [GeneratedRegex(
        @"\A\W*(?:\w+\W+){0,2}(?:qual[ei]?|quant[oaie]|chi|cosa|che|dove|quando|come|perch[eé]|which|what|who(?:m|se)?|how|when|where|why)\b|\b(?:qual[ei]|which)\b|\s(?:o|od|oppure|or)\s",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksForSomething();

    [GeneratedRegex(@"[:\n\d]", RegexOptions.CultureInvariant)]
    private static partial Regex WhatWasFound();

    // «Chi arriva domani? Rossi e Bianchi.»: the question of the person said again, and then its answer.
    private static bool IsTheirOwn(string question, string plain, string wrote) =>
        plain.AsSpan(question.Length).Trim().Length > 0 && BuilderAnswerWords.Of(question) is { Count: > 0 } words && BuilderAnswerWords.Of(wrote).ToHashSet(StringComparer.Ordinal) is var theirs
        && words.All(theirs.Contains);

    // The first of its functions that reads without being told a house or a stay.
    private static string? ForEveryHouse(BuilderContext context, AgentRequestState state, SaidQuestion? asked) =>
        context.Places.Houses.Count > 1 && state.Names.All(name => name.Kind is not (AgentRequestNameKind.House or AgentRequestNameKind.Booking)) && IsAboutAHouse(context, asked)
            ? state.Functions.FirstOrDefault(name => context.Abilities.Find(name) is { } tool && !BuilderNeeds.Requires(tool, "propertyId", "propertyIds", "bookingId"))
            : null;

    // A name nobody knows, an archived house and a stay that may be of one are not the only house still let.
    private static bool SpeaksOf(BuilderContext context, AgentRequestState state, AgentRequestName only) => state.Names.All(name => name.Kind switch
    {
        AgentRequestNameKind.House => name.Id == only.Id,
        AgentRequestNameKind.Booking => context.Places.Archived.Count == 0,
        _ => true,
    });

    private static bool IsAboutAHouse(BuilderContext context, SaidQuestion? asked) =>
        asked is not null
        && (string.Equals(asked.Kind, nameof(AgentRequestNameKind.House), StringComparison.OrdinalIgnoreCase)
            || asked.Options is { Count: > 0 } offered && offered.All(option => context.Places.Houses.Any(house => string.Equals(house.Label, option.Label, StringComparison.OrdinalIgnoreCase))));

    private static AgentRequestState ToldItIsThere(BuilderContext context, AgentRequestState state, IReadOnlyList<AgentToolDescriptor> given, AgentToolDescriptor wanted)
    {
        const string Stay = "bookingId";
        bool FindsTheStay(AgentToolDescriptor tool) => tool.Effect == AgentToolEffect.Read && tool.Gives?.Contains(Stay, StringComparison.Ordinal) == true && !BuilderNeeds.Requires(tool, Stay);

        var error = "you already have it: call it now";
        if (BuilderNeeds.Requires(wanted, Stay) && (given.FirstOrDefault(FindsTheStay) ?? context.Abilities.Tools.FirstOrDefault(FindsTheStay)) is { } finder)
        {
            error = $"you already have it. If you do not know the {Stay}, read it first with {finder.Name}: call that one now";
            state = state with { Functions = [.. state.Functions.Union([finder.Name], StringComparer.Ordinal)] };
        }

        return With(state, wanted.Name, AgentJson.Empty, AgentJson.ToElement(new { error }));
    }

    // Said where the answer of the function is read: a rule of the instructions is the first thing a small model forgets.
    private static AgentRequestState ToldToAnswer(AgentRequestState state) =>
        state.Turns is [.., { Result.ValueKind: JsonValueKind.Object } read]
            ? state with { Turns = [.. state.Turns.SkipLast(1), read with { Result = AgentToolInput.With(read.Result, new { note = "the person only asked what is there: tell them what you read here, with status done. Ask them nothing" }) }] }
            : state;

    // What the job goes on with: the read that prepares what writes, when there is one, and else what writes. With no function named by who understood the request, it is
    // the read that prepares a write and is nearest to their words.
    private static string? NextOf(AgentRequestState state, IReadOnlyList<AgentToolDescriptor> given, IReadOnlyList<string> near)
    {
        bool IsCalled(string name) => state.Turns.Any(turn => turn.Tool == name);

        var writes = given.Where(tool => tool.Effect != AgentToolEffect.Read && state.Functions.Contains(tool.Name, StringComparer.Ordinal) && !IsCalled(tool.Name)).Select(tool => tool.Name).ToList();
        var reads = given.Where(tool => tool.Prepares is { } next && !IsCalled(tool.Name) && !IsCalled(next.Tool) && (writes.Contains(next.Tool) || state.Functions.Count == 0)).Select(tool => tool.Name).ToList();
        return reads.Count == 1 || (reads.Count > 1 && writes.Count > 0) ? reads[0] : writes.FirstOrDefault() ?? near.FirstOrDefault(reads.Contains);
    }

    internal static bool HasSuccessfulWrite(BuilderContext context, AgentRequestState state) =>
        LastWrite(context, state) is { } turn && Succeeded(turn);

    private static AgentTurn? LastWrite(BuilderContext context, AgentRequestState state) =>
        state.Turns.LastOrDefault(turn => context.Abilities.Find(turn.Tool) is { Effect: not AgentToolEffect.Read });

    private static bool Succeeded(AgentTurn turn) =>
        turn.Result.ValueKind == JsonValueKind.Object && turn.Result.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String && outcome.ValueEquals("ok");

    private static string? MissingEvidence(BuilderContext context, AgentRequestState state)
    {
        if (LastWrite(context, state) is { } last)
            return Succeeded(last) ? null : last.Tool;

        var requested = Known(context, state.Functions);
        if (requested.Find(tool => tool.Effect != AgentToolEffect.Read) is { } write)
            return write.Name;

        if (context.Abilities.HasSkill && requested.Count > 0 && !state.Turns.Any(turn => state.Functions.Contains(turn.Tool, StringComparer.Ordinal) && Succeeded(turn)))
            return requested[0].Name;

        return null;
    }

    private static bool IsOnlyALook(BuilderContext context, AgentRequestState state) =>
        state.Functions.Count > 0 && state.Functions.All(name => context.Abilities.Find(name) is { Effect: AgentToolEffect.Read, AsksForData: false });

    // A contact the person gave to a question of the code is one the AI never read: when it leaves it out, or writes that it is hidden, it is still the one that was given.
    private static JsonElement? InputOf(BuilderContext context, JsonElement arguments, AgentRequestForm? form)
    {
        if (form is null || arguments.ValueKind != JsonValueKind.Object)
            return context.Refs.InInput(arguments);

        var contacts = form.Input.EnumerateObject().Where(IsAContact).ToDictionary(member => member.Name, member => member.Value, StringComparer.Ordinal);
        var hidden = arguments.EnumerateObject()
            .Where(member => contacts.ContainsKey(member.Name) && member.Value.ValueKind == JsonValueKind.String && member.Value.GetString() == AgentPromptPatterns.PlaceholderOfMember(member.Name))
            .Select(member => member.Name).ToArray();
        return context.Refs.InInput(AgentToolInput.Without(arguments, hidden)) is { } input ? AgentToolInput.With(AgentJson.ToElement(contacts), input) : null;
    }

    private static JsonElement WithoutContacts(JsonElement input) => AgentToolInput.Without(input, [.. input.EnumerateObject().Where(IsAContact).Select(member => member.Name)]);

    private static bool IsAContact(JsonProperty member) => AgentPromptPatterns.PlaceholderOfMember(member.Name) is not null;

    internal static IReadOnlyList<string> Needed(AgentRequestState state) => [.. state.Functions.Concat(state.Turns.Select(turn => turn.Tool)).Append(BuilderPrompts.Guide).Distinct(StringComparer.Ordinal)];

    // What the job needs, what was already used and what the words speak of. The others are only named: the model says when it wants one.
    internal static IReadOnlyList<AgentToolDescriptor> Given(BuilderContext context, IReadOnlyList<string> needed, IReadOnlyList<string> near)
    {
        var known = Known(context, needed);
        var others = Known(context, near.Except(needed, StringComparer.Ordinal));

        // To answer a question on the data nothing has to be written, and a function that collects the values of a booking would start asking for them.
        if (context.State.Form is null && IsOnlyALook(context, context.State))
            others.RemoveAll(tool => tool.Effect != AgentToolEffect.Read || tool.AsksForData);
        var given = known.Concat(BuilderFocus.WithRoom(known, others)).ToHashSet();

        // Always in the order of the catalogue: a provider that remembers the beginning of the request before reads them again for less.
        return [.. context.Abilities.Tools.Where(given.Contains)];
    }

    private static List<AgentToolDescriptor> Known(BuilderContext context, IEnumerable<string> names) => [.. names.Select(context.Abilities.Find).OfType<AgentToolDescriptor>()];

    /// <summary>Carries out what the person said yes to. The yes is already saved: the runner reads it from there and not from here.</summary>
    /// <returns>The result, and the conversation that goes on from it. The action stays open when nobody knows how it ended: the same key finds out.</returns>
    internal async Task<(AgentToolResult Result, AgentRequestState State)> CarryOutAsync(BuilderContext context, Guid requestId, CancellationToken ct)
    {
        var state = context.State;
        var action = state.Action!;
        var result = await runner.RunAsync(action.Tool, CallOf(context, action.Key, action.Input, dryRun: false), LimitsOf(context), ct);
        if (result.Outcome == AgentStepOutcome.Failed)
            return (result, state);

        // Between the question and the yes something changed: the yes was for what the other question said.
        var tool = context.Abilities.Find(action.Tool);
        if (result.Outcome == AgentStepOutcome.NeedsConfirmation && tool is not null)
            return (result, Ask(context, requestId, state with { Action = null }, tool, action.Input, action.Written, result));

        state = With(state with { Action = null }, action.Tool, action.Written ?? AgentJson.Empty, ResultOf(result));
        if (tool is not null && needs.Of(tool, result) is { } need && AskFor(context, state, tool.Name, need.Input ?? action.Input, need, problem: null) is { Gap: null } asking)
            return (result, asking.State);

        return (result, result.Outcome == AgentStepOutcome.Ok ? state with { Form = null } : state);
    }

    /// <summary>The page of what was done, when the function says where it is.</summary>
    internal static string? PageOf(AgentToolResult result) =>
        result.Evidence?.Select(evidence => evidence.Reference).FirstOrDefault(reference => reference.StartsWith("/app/", StringComparison.Ordinal) && !reference.Contains("//", StringComparison.Ordinal) && !reference.Contains('\\'));

    // No word of this question is of the model: the function wrote its values, from what will really be used, and CasaZen the sentence.
    private AgentRequestState Ask(BuilderContext context, Guid requestId, AgentRequestState state, AgentToolDescriptor tool, JsonElement input, JsonElement? written, AgentToolResult preview)
    {
        var number = state.Actions + 1;
        var facts = preview.Confirmation?.Facts ?? NoFacts;
        var action = new AgentRequestAction(tool.Name, input, AgentToolInput.Fingerprint(tool, input), AgentRequestAction.KeyOf(requestId, number), null, null) { Written = written }
            .Asking(preview.Confirmation);
        var code = preview.Confirmation?.Code is { Length: > 0 } own and not (AgentReasons.ToolNeedsConfirmation or AgentReasons.ToolAmountOverLimit) ? own : tool.Name;
        var asks = texts.Question(new AgentQuestion(code, facts, []));
        var isWritten = asks.Title != texts.Question(new AgentQuestion(string.Empty, NoFacts, [])).Title;

        var amount = AmountOf(action, Currency);
        var known = isWritten
            ? NamesIn(context, input).Append(amount).OfType<string>().Where(part => !$"{asks.Title} {asks.Detail}".Contains(part, StringComparison.OrdinalIgnoreCase))
            : new[] { NameOf(tool.Name) }.Concat(NamesIn(context, input)).Concat(DaysIn(input)).Append(amount).OfType<string>();
        var detail = string.Join(" · ", known.Distinct(StringComparer.CurrentCultureIgnoreCase));

        // With an open form the last call already shows the AI all of this but the contacts.
        return (state.Said(new AgentRequestMessage(AgentRequestMessage.Casazen, isWritten ? asks.Detail ?? string.Empty : string.Empty) { IsNotForTheAi = state.Form is not null }) with
        {
            Action = action,
            Actions = number,
            Names = WithGuest(state.Names, facts),
        }).Asking(new AgentRequestQuestion(isWritten ? asks.Title : AgentBuilderTexts.Of("ConfirmAction"), AgentRequestQuestionKind.Choice, AgentRequestQuestionPurpose.Confirm)
        {
            Options = [new AgentRequestOption(BuilderKeys.Yes, AgentBuilderTexts.Of("OptionYes"), detail.Length > 0 ? detail : null), new AgentRequestOption(BuilderKeys.No, AgentBuilderTexts.Of("OptionNo"))],
            AllowText = true,
        });
    }

    // The question can name a guest the person never named: from here on the model has to read a reference in its place.
    private static IReadOnlyList<AgentRequestName> WithGuest(IReadOnlyList<AgentRequestName> names, IReadOnlyDictionary<string, string> facts) =>
        facts.TryGetValue("guest", out var guest) && guest.Length > 0 && !names.Any(name => string.Equals(name.Label, guest, StringComparison.OrdinalIgnoreCase))
            ? [.. names, new AgentRequestName(AgentRequestNameKind.Guest, guest, null, guest)]
            : names;

    private string? NameOf(string tool) => texts.Tool(tool) is var name && name != tool ? name : null;

    private static string? AmountOf(AgentRequestAction action, string currency) =>
        action.Amount is { } amount ? AgentAmounts.Format(amount, action.Currency ?? currency) : null;

    private static IEnumerable<string> NamesIn(BuilderContext context, JsonElement input)
    {
        var known = context.State.Names.Concat(context.Places.Houses).Concat(context.Places.Archived).Concat(context.Places.Suppliers).Concat(context.Places.Colleagues).Concat(context.Places.Owners)
            .Where(name => name.Id is not null)
            .GroupBy(name => name.Id!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Label, StringComparer.OrdinalIgnoreCase);
        return Strings(input).Select(value => known.GetValueOrDefault(value)).OfType<string>().Distinct(StringComparer.CurrentCulture);
    }

    private static IEnumerable<string> DaysIn(JsonElement input) => Strings(input)
        .Select(value => value.Length >= 10 && value[4] == '-' && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day.ToString("d MMMM yyyy", CultureInfo.CurrentUICulture)
            : null)
        .OfType<string>()
        .Distinct(StringComparer.Ordinal);

    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()!],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => value.EnumerateObject().SelectMany(member => Strings(member.Value)),
        _ => [],
    };

    internal static List<AgentModelMessage> Messages(BuilderContext context, AgentRequestState state, string? wish)
    {
        var messages = new List<AgentModelMessage>
        {
            new(AgentModelRole.User, BuilderFlowText.Compact(new
            {
                today = context.Today(),
                easter = BuilderDays.EasterIn(context.Said, RomeCalendar.DateInRome(context.Now)),
                wish,
                conversation = context.Conversation(),
                known = context.KnownNames(withIds: true),
                files = context.Files(),
                place = context.Place(),
                asked = state.Form?.Need is { } need ? new { need.Argument, need.Question, options = need.Choices.Select(choice => new { choice.Label, values = choice.Input }) } : null,
            })),
        };
        // Every call sends all the answers again: the long ones are whole only while they are new.
        for (var i = 0; i < state.Turns.Count; i++)
        {
            var turn = state.Turns[i];
            var result = turn.Result.GetRawText();
            messages.Add(new AgentModelMessage(AgentModelRole.Assistant, string.Empty, turn.CallId, turn.Tool, turn.Arguments.GetRawText()));
            messages.Add(new AgentModelMessage(
                AgentModelRole.Tool,
                result.Length > MaxOldResultLength && i < state.Turns.Count - WholeResults ? AgentJson.Serialize(new { note = "you already read this answer: ask again if you need the rest", start = result[..MaxOldResultLength] }) : result,
                turn.CallId, turn.Tool));
        }

        return messages;
    }

    // Every write asks, whatever the amount and the way of working of the organization: nobody gave this one a permission yet. The highest amount is a limit of the flows: here it would
    // only take the place of the question of the function, which knows more, for example that a card is charged.
    private AgentExecutionLimits LimitsOf(BuilderContext context) => new(
        options.Value.MaxToolCalls, options.Value.MaxOutputTokens, AgentExecutionLimits.Unlimited, Currency, AgentAutonomy.Ask,
        [.. context.Abilities.Tools.Select(tool => tool.Name).Where(name => catalog.Find(name) is not null)], context.Abilities.Reach.PropertyIds is { } houses ? [.. houses] : null);

    private static AgentToolCall CallOf(BuilderContext context, string key, JsonElement input, bool dryRun) => new(context.OrgId, context.UserId, null, key, input, dryRun) { AskedNow = true };

    private static JsonElement ResultOf(AgentToolResult result)
    {
        var written = AgentJson.ToElement(new { outcome = result.Outcome, reason = result.ReasonCode, output = result.Output });
        return written.GetRawText().Length <= MaxResultLength
            ? written
            : AgentJson.ToElement(new { outcome = result.Outcome, reason = result.ReasonCode, note = "the answer is too long: ask for less, for example fewer days", start = result.Output!.Value.GetRawText()[..(MaxResultLength / 2)] });
    }

    private static AgentRequestState With(AgentRequestState state, string tool, JsonElement arguments, JsonElement result)
    {
        // While a function is being given its values each call takes the place of the one before it: the AI pays for every call it reads again.
        IReadOnlyList<AgentTurn> before = state.Turns is [.., var last] && last.Tool == tool && state.Form?.Tool == tool ? [.. state.Turns.SkipLast(1)] : state.Turns;
        var number = before is [.., var latest] && int.TryParse(latest.CallId.AsSpan(CallPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var known) ? known + 1 : 1;
        return state with { Turns = [.. before.TakeLast(MaxTurns - 1), new AgentTurn(string.Create(CultureInfo.InvariantCulture, $"{CallPrefix}{number}"), tool, arguments, result)] };
    }
}
