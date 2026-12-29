using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Search;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// One turn of the conversation: what the person means, one question at a time when something is missing, and then the outcome. The AI understands and writes; every choice about
/// what may be shown, asked, changed or done is of the code.
/// </summary>
public sealed partial class BuilderConversation(
    AgentFlowComposer composer, BuilderDirectory directory, BuilderActions actions, BuilderModel model, IAgentMemoryRequests memory, BuilderSignals signals, IOptions<AgentBuilderOptions> options,
    ILogger<BuilderConversation> logger)
{
    private const string RememberThat = "Ricordati che ";

    /// <summary>Reads the whole conversation again and goes on from its last words.</summary>
    internal Task<BuilderTurn> GoOnAsync(AgentRequest request, AgentRequestState state, CancellationToken ct) => GoOnAsync(request, state, before: null, ct);

    /// <param name="before">What was understood the first time, when it ended with a question that may be needless: it is asked only if nothing better comes out now.</param>
    private async Task<BuilderTurn> GoOnAsync(AgentRequest request, AgentRequestState state, Understanding? before, CancellationToken ct)
    {
        state = await PlacedAsync(request, state, ct);
        var context = await ContextAsync(request, state, ct);
        if (!context.Abilities.HasAi)
            return BuilderTurn.Stop(state, new AgentRequestGap(AgentBuilderTexts.Of("GapPlanTitle"), AgentBuilderTexts.Of("GapAiDetail"), null));

        // Who is written with their whole name needs nobody to recognise them, and a flow can name only who is known.
        if (BuilderDirectory.WrittenIn(context.Said, context.Places).Where(name => !state.Names.Any(known => known.Kind == name.Kind && known.Id == name.Id)).ToList() is { Count: > 0 } written)
            context = Again(context, state = state with { Names = [.. state.Names, .. written] });

        using var shield = AgentPromptShield.Enter(BuilderShield.For(context.Places, state, context.Abilities));
        var mayAsk = before is null && context.MayAsk(options.Value);
        BuilderTrace.Current?.Cards.UnionWith(context.Near.Cards(context.Said).Select(card => card.Key));
        var answer = await model.AskAsync<Understanding>(
            new BuilderCall(context, BuilderSchemas.Understanding, BuilderPrompts.Understand(context, mayAsk), [new AgentModelMessage(AgentModelRole.User, BuilderPrompts.RequestOf(context))]), ct);
        if (answer.Value is not { } said)
            return before?.Question is { } still ? Ask(context, still, before.Functions, BuilderQuestionStages.Understand) : BuilderTurn.TryLater(state, answer.Failure);

        logger.LogInformation("Request {RequestId} of org {OrgId} was understood as {Intent}", request.Id, request.OrgId, said.Intent);
        BuilderTrace.Current?.Wrote("understand", said);

        said = AsHelp(context, AsAutomation(context, said));
        if (said is { Intent: Understanding.Change, Flows: [var only] } && !state.Place.Separate && context.Refs.Flow(only) is { CanEdit: false } theirs)
            return BuilderTurn.Stop(state, SomebodyElses(theirs));

        var (named, question) = await NamesAsync(context, said, ct);
        if (named.Count > state.Names.Count)
        {
            state = state with { Names = named };
            context = Again(context, state);
        }

        if (question is not null)
        {
            BuilderQuestionStages.Asked(BuilderQuestionStages.Name);
            return BuilderTurn.Ask(state, question);
        }

        if (await StayOfTheGuestAsync(context, said, ct) is { } stay)
            context = Again(context, state = state with { Names = [.. state.Names, stay] });
        // Whatever changes something is shown before the yes, and by the code: a yes asked here would be for nothing.
        if (said.Question is { } sure && (BuilderSpareQuestions.IsOnlyToBeSure(sure.Text) || BuilderSpareQuestions.IsOne(sure, said, context.Said) || BuilderDays.IsWronglyPast(sure.Text, RomeCalendar.DateInRome(context.Now))))
            said = said with { Question = null, Intent = said is { Intent: Understanding.Unclear, Functions.Count: > 0 } ? Understanding.Action : said.Intent };
        if ((IsWhichHouse(said.Question) || said.Intent == Understanding.Action) && context.Places.Houses is [var home])
        {
            // Who has one house speaks of that one.
            if (IsWhichHouse(said.Question))
                said = said with { Question = null };
            // A stay they opened may be of a house that was archived since.
            if (!state.Names.Any(name => name.Kind == AgentRequestNameKind.House || (name.Kind == AgentRequestNameKind.Booking && context.Places.Archived.Count > 0)))
                context = Again(context, state = state with { Names = [.. state.Names, home with { Words = home.Label }] });
        }

        if (said.Question is { } asked && mayAsk && !IsAnswered(context, said, asked) && !IsForWhoReads(context, said) && said.Intent is not (Understanding.OpenPage or Understanding.Unsupported) && !IsAskedByAFunction(context, said) && !IsOnlyRead(context, said) && !IsForTheDraft(context, said))
        {
            switch (BuilderFirstLook.At(context, said, asked))
            {
                case FirstQuestion.Ask:
                    return Ask(context, asked, said.Functions, BuilderQuestionStages.Understand);
                case FirstQuestion.Decide:
                    return await GoOnAsync(request, state, said, ct);
                default:
                    said = said with { Intent = Understanding.Action, Question = null };
                    break;
            }
        }

        using var known = AgentPromptShield.Enter(BuilderShield.For(context.Places, state, context.Abilities));
        return said.Intent switch
        {
            Understanding.Automation or Understanding.Change => await ComposeAsync(context, said, ct),
            Understanding.Action => await ActAsync(context, request.Id, said, ct),
            Understanding.OpenPage when said.Page is { } page => Open(context, page, said.Reply),
            Understanding.Remember => await RememberAsync(context, said.Memory ?? said.Wish, null, ct),
            Understanding.Unsupported => Lacks(context, said),
            _ when before?.Question is { } first => Ask(context, first, before.Functions, BuilderQuestionStages.Understand),
            _ => mayAsk ? AskInTheirWords(state, "AskWhat", BuilderQuestionStages.Understand) : BuilderTurn.Stop(state, NotUnderstood()),
        };
    }

    /// <summary>The person wants a flow of its own and not the change of the one that is there.</summary>
    internal async Task<BuilderTurn> SeparateAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        state = state with { Place = state.Place with { Separate = true, Intent = null, FlowId = null }, Proposal = null };
        return await AgainAsync(request, state, null, ct);
    }

    /// <summary>Writes the flow again on what is there now, without asking what was already understood.</summary>
    /// <param name="changedFlow">The flow the draft was a change of: it has to be read again as it is now.</param>
    internal async Task<BuilderTurn> AgainAsync(AgentRequest request, AgentRequestState state, Guid? changedFlow, CancellationToken ct)
    {
        var context = await ContextAsync(request, state, ct);
        using var shield = AgentPromptShield.Enter(BuilderShield.For(context.Places, state, context.Abilities));
        return await ComposeAsync(
            context,
            changedFlow is { } flow && context.Refs.OfFlow(flow) is { } reference ? new Understanding { Intent = Understanding.Change, Flows = [reference] } : new Understanding { Intent = Understanding.Automation },
            ct);
    }

    /// <summary>The answer to «which one do you mean?»: one of the real ones, or a name nobody knows, which stays as it was written.</summary>
    internal async Task<(AgentRequestState State, string Said)> ChooseAsync(AgentRequest request, AgentRequestState state, AgentRequestName about, string answer, CancellationToken ct)
    {
        var context = await ContextAsync(request, state, ct);
        var words = about.Words.Length > 0 ? about.Words : answer;
        var found = context.Places.Of(about.Kind).FirstOrDefault(name => string.Equals(name.Id, answer, StringComparison.OrdinalIgnoreCase));
        if (found is null && about.Kind == AgentRequestNameKind.Booking && Guid.TryParse(answer, out var booking))
            found = await directory.BookingAsync(request.OrgId, context.Abilities.Reach, booking, ct);
        if (found is null && state.Question?.Options.FirstOrDefault(option => option.Key == answer) is { } option)
            found = new AgentRequestName(about.Kind, words, option.Key, option.Label);
        if (found is null && await directory.FindAsync(request.OrgId, context.Places, context.Abilities.Reach, about.Kind, answer, ct) is [var only])
            found = only;

        var name = found is null ? new AgentRequestName(about.Kind, words, null, answer) : found with { Words = words };
        return (state with { Names = [.. state.Names.Where(other => other.Kind != name.Kind || !SameWords(other.Words, words)), name] }, name.Label);
    }

    /// <summary>The answer becomes the first choice of the same question, the next time.</summary>
    /// <param name="state">Already with the answer.</param>
    internal async Task LearnAsync(AgentRequest request, AgentRequestState state, AgentRequestQuestion question, string answer, CancellationToken ct)
    {
        if (!BuilderSignals.CanTeach(state, question, answer))
            return;

        var subject = question.About is not { } about ? (Guid?)null
            : state.Names.LastOrDefault(name => name.Kind == about.Kind) is { Id: { } id } && Guid.TryParse(id, out var chosen) ? chosen
            : null;
        await signals.AnsweredAsync(await ContextAsync(request, state, ct), question, answer, subject, ct);
    }

    internal async Task<BuilderTurn> RememberChosenAsync(AgentRequest request, AgentRequestState state, string sentence, AgentMemorySubjectView chosen, CancellationToken ct) =>
        await RememberAsync(await ContextAsync(request, state, ct), sentence, chosen, ct);

    /// <summary>The answer to what a function asked. What its kind says goes straight to the function; anything else is for the AI, which finds the job where it is.</summary>
    /// <param name="chosen">The words of the option, when it is one.</param>
    internal async Task<BuilderTurn> FillInAsync(AgentRequest request, AgentRequestState state, string answer, string? chosen, CancellationToken ct)
    {
        var context = await ContextAsync(request, state, ct);
        var need = state.Form!.Need!;
        var reading = BuilderAnswerReader.Read(
            need, answer, RomeCalendar.DateInRome(context.Now), context.Places.Houses, [.. state.Messages.Where(message => message.From == AgentRequestMessage.You).Select(message => message.Text)]);
        var words = chosen ?? (need.Kind == AgentToolNeedKind.House && Guid.TryParse(answer, out var house) ? context.Places.HouseName(house) : null) ?? answer;
        if (reading is { Values: null, Problem: null })
            return await ResumeAsync(request, state.Said(AgentRequestMessage.You, words), ct);

        state = state.Said(new AgentRequestMessage(AgentRequestMessage.You, words) { IsNotForTheAi = need.Kind is AgentToolNeedKind.Email or AgentToolNeedKind.Phone }) with { Question = null };
        if (need.Kind == AgentToolNeedKind.PersonName && reading.Values is { } named)
        {
            var guest = await GuestAsync(context, named.GetProperty(need.Argument).GetString()!, ct);
            state = state with { Names = [.. state.Names.Where(name => name != guest), guest] };
            reading = new BuilderReading(BuilderForm.KnownFor(need with { Again = false }, AgentJson.Empty, [guest]));
        }

        context = Again(context, state);
        using var shield = AgentPromptShield.Enter(BuilderShield.For(context.Places, state, context.Abilities));
        return Read(context, reading.Values is { } values ? await actions.FillAsync(context, request.Id, values, ct) : actions.AskAgain(context, reading), didSomething: false, null);
    }

    /// <summary>Goes on with a job that is already understood. What the person wants is read again from the start only when it is something else.</summary>
    internal async Task<BuilderTurn> ResumeAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        state = state with { Question = null, Action = null };
        var context = await ContextAsync(request, state, ct);
        if (!context.Abilities.HasAi)
            return BuilderTurn.Stop(state, new AgentRequestGap(AgentBuilderTexts.Of("GapPlanTitle"), AgentBuilderTexts.Of("GapAiDetail"), null));

        // The functions want the identifier of a house, and only what is known has one.
        var houses = BuilderForm.HousesIn(state.Messages.Last(message => message.From == AgentRequestMessage.You).Text, context.Places.Houses).Where(house => !state.Names.Any(name => name.Id == house.Id)).ToList();
        if (houses.Count > 0)
            context = Again(context, state = state with { Names = [.. state.Names, .. houses.Select(house => house with { Words = house.Label })] });

        using var shield = AgentPromptShield.Enter(BuilderShield.For(context.Places, state, context.Abilities));
        var work = await actions.GoOnAsync(context, request.Id, null, ct);
        return work.Answer?.Status == ActionAnswer.Other ? await GoOnAsync(request, work.State.Reopened(), ct) : Read(context, work, didSomething: false, null);
    }

    /// <summary>Does what the person just said yes to, and goes on with the rest of the job.</summary>
    internal async Task<BuilderTurn> CarryOutAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        var context = await ContextAsync(request, state, ct);
        using var shield = AgentPromptShield.Enter(BuilderShield.For(context.Places, state, context.Abilities));
        var (result, after) = await actions.CarryOutAsync(context, request.Id, ct);
        if (result.Outcome == AgentStepOutcome.Failed)
            return AskToRetry(after);
        if (after.Question is not null)
            return new BuilderTurn(after, AgentRequestStatus.Asking);

        // The code asked for the values and the person saw them all before the yes: the AI has nothing to add.
        if (result.Outcome == AgentStepOutcome.Ok && state is { Form: not null, IsOneCall: true })
            return Did(after.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("ActionDone")), BuilderActions.PageOf(result));

        var turn = Read(context with { State = after }, await actions.GoOnAsync(context with { State = after }, request.Id, null, ct), didSomething: result.Outcome == AgentStepOutcome.Ok, BuilderActions.PageOf(result));

        // The write was done: the AI that stops answering right after it cannot make it look undone.
        return turn.State.Question?.Purpose == AgentRequestQuestionPurpose.Retry && result.Outcome == AgentStepOutcome.Ok
            ? Did(after.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("ActionDone")), BuilderActions.PageOf(result))
            : turn;
    }

    internal static BuilderTurn AskToRetry(AgentRequestState state) => BuilderTurn.Ask(
        state,
        new AgentRequestQuestion(AgentBuilderTexts.Of("RetryAction"), AgentRequestQuestionKind.Choice, AgentRequestQuestionPurpose.Retry)
        {
            Options = [new AgentRequestOption(BuilderKeys.Retry, AgentBuilderTexts.Of("OptionRetry"))],
        });

    private async Task<BuilderContext> ContextAsync(AgentRequest request, AgentRequestState state, CancellationToken ct) =>
        await composer.ContextAsync(request.OrgId, request.UserId, state, AgentTokenPurposes.Agents, ct) with { Subject = request.Id };

    // The house and the booking of the open page are what the person speaks of when they name none.
    private async Task<AgentRequestState> PlacedAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        if (state.Names.Count > 0 || state.Place is { PropertyId: null, BookingId: null })
            return state;

        var context = await ContextAsync(request, state, ct);
        var names = new List<AgentRequestName>();
        if (state.Place.PropertyId is { } house && context.Places.HouseName(house) is { } label)
            names.Add(new AgentRequestName(AgentRequestNameKind.House, label, house.ToString("D"), label));
        if (state.Place.BookingId is { } id && await directory.BookingAsync(request.OrgId, context.Abilities.Reach, id, ct) is { } booking)
            names.Add(booking with { Words = booking.Label });
        return state with { Names = names };
    }

    // The references are numbered on the names: new names, new references.
    private static BuilderContext Again(BuilderContext context, AgentRequestState state) =>
        new(context.OrgId, context.UserId, context.Abilities, context.Places, context.Flows, state, context.Now, context.Purpose) { Subject = context.Subject };

    // The person names the guest and the functions of a stay want the booking: a small model that has to look for it writes an identifier of its own.
    private async Task<AgentRequestName?> StayOfTheGuestAsync(BuilderContext context, Understanding said, CancellationToken ct)
    {
        var names = context.State.Names;
        if (names.Any(name => name.Kind == AgentRequestNameKind.Booking) || names.Where(name => name.Kind == AgentRequestNameKind.Guest).ToList() is not [{ Id: { } id } guest])
            return null;

        var takesABooking = (said.Functions ?? []).Select(context.Abilities.Find).Any(tool => tool is not null && BuilderNeeds.Properties(tool) is { ValueKind: JsonValueKind.Object } taken && taken.TryGetProperty("bookingId", out _));
        return takesABooking && await directory.OnlyStayOfAsync(context.OrgId, context.Abilities.Reach, Guid.Parse(id), ct) is { } stay ? stay with { Words = guest.Words } : null;
    }

    private async Task<(IReadOnlyList<AgentRequestName> Names, AgentRequestQuestion? Question)> NamesAsync(BuilderContext context, Understanding said, CancellationToken ct)
    {
        var names = context.State.Names.ToList();
        AgentRequestQuestion? question = null;
        foreach (var item in said.Names)
        {
            var words = context.Refs.InText(item.Text);
            if (string.IsNullOrWhiteSpace(words) || context.Refs.Name(item.Text) is not null || !Enum.TryParse<AgentRequestNameKind>(item.Kind, ignoreCase: true, out var kind)
                || names.Exists(name => name.Kind == kind && (SameWords(name.Words, words) || SameWords(name.Label, words))))
            {
                continue;
            }

            var found = await directory.FindAsync(context.OrgId, context.Places, context.Abilities.Reach, kind, words, ct);
            if (found is [var only])
            {
                if (only.Id is null || !names.Exists(name => name.Kind == kind && name.Id == only.Id))
                    names.Add(only with { Words = words });
            }
            // «Disdici il soggiorno di Rossi»: whichever it is the answer is the same, and asking for it would promise something that cannot be done.
            else if (kind == AgentRequestNameKind.Booking && IsForThePerson(context))
                names.Add(new AgentRequestName(kind, words, null, words));
            // A guest nobody knows is a new guest.
            else if (found.Count == 0 && kind == AgentRequestNameKind.Guest)
                names.Add(new AgentRequestName(kind, words, null, words));
            else
                question ??= WhichOne(context, kind, words, found);
        }

        return (names, question);
    }

    // The same whole name is the same guest, as when it is written in the request: the question before the yes shows their e-mail.
    private async Task<AgentRequestName> GuestAsync(BuilderContext context, string name, CancellationToken ct)
    {
        var found = await directory.FindAsync(context.OrgId, context.Places, context.Abilities.Reach, AgentRequestNameKind.Guest, name, ct);
        return found.Where(guest => SameWords(guest.Label, name)).ToList() is [var only] ? only with { Words = name } : new AgentRequestName(AgentRequestNameKind.Guest, name, null, name);
    }

    // Only on the first words: after them the person may have said that once is enough.
    private static Understanding AsAutomation(BuilderContext context, Understanding said)
    {
        var state = context.State;
        if (said.Intent is not (Understanding.Action or Understanding.Unclear) || state.Messages.Count(message => message.From == AgentRequestMessage.You) != 1)
            return said;

        var isOfOneStay = state.Place.BookingId is not null || said.Names.Concat(state.Names.Select(name => new SaidName(name.Kind.ToString(), name.Label)))
            .Any(name => name.Kind.Equals(nameof(AgentRequestNameKind.Booking), StringComparison.OrdinalIgnoreCase) || name.Kind.Equals(nameof(AgentRequestNameKind.Guest), StringComparison.OrdinalIgnoreCase));
        var addsToAFlow = state.Place is { FlowId: not null, Separate: false, Intent: AgentRequestIntents.AddStep or AgentRequestIntents.AddAgent };
        return addsToAFlow || (!isOfOneStay && WaitsForSomething(context, said)) || BuilderRecurrence.IsAskedFor(context.Said) || (!isOfOneStay && BuilderRecurrence.IsAboutEveryStay(context.Said))
            ? said with { Intent = Understanding.Automation, Wish = string.IsNullOrWhiteSpace(said.Wish) ? context.Said : said.Wish }
            : said;
    }

    // «Addebito respinto? Devo saperlo»: the flow that was found starts when something happens, so there is nothing to do now.
    private static bool WaitsForSomething(BuilderContext context, Understanding said) =>
        said is { Intent: Understanding.Action, Functions.Count: 0, Exact: true, Once: false } && !BuilderRecurrence.IsAboutOneDay(context.Said)
        && context.Abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready?.Trim()) is { } ready
        && (ready.Routines.Count > 0 || ready.Definition.Triggers.Any(trigger => trigger.Kind == AgentTriggerKind.Event));

    // «Come creo un automatismo?» asks how it is done, and the guide says it: it is not a function that is missing.
    private static Understanding AsHelp(BuilderContext context, Understanding said) =>
        said.Intent == Understanding.Unsupported && BuilderActions.IsForTheGuide(context.State) && context.Abilities.Find(BuilderPrompts.Guide) is not null
            ? said with { Intent = Understanding.Action, Functions = [BuilderPrompts.Guide], Lacking = null }
            : said;

    // A look at the data changes nothing: who reads it finds by itself what is there, and still asks when two answers would really be different.
    private static bool IsOnlyRead(BuilderContext context, Understanding said) =>
        said is { Intent: Understanding.Action, Functions.Count: > 0 }
        && said.Functions.All(name => context.Abilities.Find(BuilderPlanRepair.Known(name, context.Abilities.Vocabulary.Tools)) is { Effect: AgentToolEffect.Read, AsksForData: false });

    // «Fino a che importo?» to who has just written «fino a 80 euro», or «alza a 90 il limite» of a flow. The currency of a flow is always the same, and so is what its limit
    // is for: each time it works.
    private static bool IsAnswered(BuilderContext context, Understanding said, SaidQuestion asked) =>
        (asked.Kind == "amount" && (BuilderSpareQuestions.SaysMoneyToSpend(context.Said) || (asked.Options is not { Count: > 0 } && said.Intent is Understanding.Automation or Understanding.Change && BuilderSpareQuestions.SaysTheAmount(context.Said))))
        || (said.Intent is Understanding.Automation or Understanding.Change && BuilderSpareQuestions.AsksOfTheirAmount(asked, context.Said))
        || WhichCurrency().IsMatch(asked.Text) || IsAboutWhoIsKnown(context, asked);

    // «Quale prenotazione di Ginevra?» when the only one she has was found, «per quale casa?» when the stay says it. Who speaks of another one, or of a new one, is still asked.
    private static bool IsAboutWhoIsKnown(BuilderContext context, SaidQuestion asked)
    {
        if (asked.Kind is not { Length: > 0 } written || !char.IsLetter(written[0]) || !Enum.TryParse<AgentRequestNameKind>(written, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
            return false;

        // «Quale prenotazione vuoi cancellare?»: whichever it is, only the person can do it.
        if (kind == AgentRequestNameKind.Booking && IsForThePerson(context))
            return true;
        if (AnotherOne().IsMatch(asked.Text) || AnotherOne().IsMatch(context.Said))
            return false;

        var known = context.State.Names.Where(name => name.Id is not null).ToList();
        return known.Count(name => name.Kind == kind) == 1
            || (kind == AgentRequestNameKind.House && known.TrueForAll(name => name.Kind != AgentRequestNameKind.House) && known.Count(name => name.Kind == AgentRequestNameKind.Booking) == 1);
    }

    private static bool IsWhichHouse(SaidQuestion? asked) => string.Equals(asked?.Kind, nameof(AgentRequestNameKind.House), StringComparison.OrdinalIgnoreCase);

    // After one answer the rest is for who can read the data: whether a stay has begun is written there.
    private static bool IsForWhoReads(BuilderContext context, Understanding said) =>
        said is { Intent: Understanding.Action, Functions.Count: > 0 } && context.Abilities.Tools.Count > 0
        && (context.State.Messages.Count(message => message.From == AgentRequestMessage.You) > 1 || (said.Question is { } asked && BuilderRecurrence.OffersEveryTime(asked)));

    // A question on the data the search found a card for: the function that also collects the values of a new booking would ask for all of them.
    private static IReadOnlyList<string> FunctionsOf(BuilderContext context, Understanding said)
    {
        var tools = said.Functions.Select(name => context.Abilities.Find(BuilderPlanRepair.Known(name, context.Abilities.Vocabulary.Tools))).OfType<AgentToolDescriptor>().ToList();
        var collects = tools.Exists(tool => tool.AsksForData) && tools.TrueForAll(tool => tool.Effect == AgentToolEffect.Read);
        if (collects && context.Near.Cards(context.Said).FirstOrDefault() is { Outcome: AgentRequestOutcomes.Action, Uses: { Count: > 0 } uses }
            && uses.All(name => context.Abilities.Find(name) is { Effect: AgentToolEffect.Read, AsksForData: false }))
        {
            return [.. uses];
        }

        return [.. tools.Select(tool => tool.Name)];
    }

    // Who understands the request sees only what functions are for: which value to ask next is known by the function.
    private static bool IsAskedByAFunction(BuilderContext context, Understanding said) =>
        said.Intent == Understanding.Action && said.Functions.Any(name => context.Abilities.Find(name) is { AsksForData: true });

    // Nothing starts before the person sees the draft: a detail is quicker to read and correct there than to be asked first. Who writes the flow still asks when two really different
    // ones would come out of it.
    private static bool IsForTheDraft(BuilderContext context, Understanding said) =>
        context.Abilities.HasSkill && !string.IsNullOrWhiteSpace(said.Wish)
        && (said.Intent == Understanding.Automation || (said is { Intent: Understanding.Change, Flows: [var flow] } && context.Refs.Flow(flow) is not null));

    private static bool IsForThePerson(BuilderContext context) =>
        context.Near.Cards(context.Said) is { Count: > 0 } cards && cards.All(card => card.Outcome is AgentRequestOutcomes.NotPossible or AgentRequestOutcomes.Navigation);

    private static AgentRequestQuestion WhichOne(BuilderContext context, AgentRequestNameKind kind, string words, IReadOnlyList<AgentRequestName> found)
    {
        var text = found.Count > 1
            ? AgentBuilderTexts.Of($"Which{kind}", words)
            : AgentBuilderTexts.Of($"Unknown{kind}", words);
        var among = found.Count > 0 ? found : context.Places.Of(kind);
        return new AgentRequestQuestion(text, KindOf(kind, among.Count > 0), AgentRequestQuestionPurpose.Name)
        {
            Options = OptionsOf(kind, among),
            AllowText = true,
            About = new AgentRequestName(kind, words, null, words),
        };
    }

    /// <param name="functions">What the job was understood to need, or <c>null</c> when the answer is not worth remembering.</param>
    /// <param name="stage">One of <see cref="BuilderQuestionStages"/>.</param>
    private static BuilderTurn Ask(BuilderContext context, SaidQuestion asked, IReadOnlyList<string>? functions, string stage)
    {
        BuilderQuestionStages.Asked(stage);
        var topics = context.Abilities.HasSkill ? functions : null;
        var text = BuilderPlanReader.Cut(context.Refs.InText(asked.Text), 200) ?? AgentBuilderTexts.Of("AskWhat");
        var state = context.State.CountingAQuestion();
        if (Enum.TryParse<AgentRequestNameKind>(asked.Kind, ignoreCase: true, out var kind) && Enum.IsDefined(kind))
        {
            var among = context.Places.Of(kind);
            return BuilderTurn.Ask(state, BuilderAnswered.Propose(
                new AgentRequestQuestion(text, KindOf(kind, among.Count > 0), AgentRequestQuestionPurpose.Detail)
                {
                    Options = OptionsOf(kind, among),
                    AllowText = true,
                    About = new AgentRequestName(kind, string.Empty, null, string.Empty),
                    Topics = topics,
                },
                context.Abilities.Answered, context.Places));
        }

        var options = (asked.Options ?? [])
            .Select((option, index) => (Label: BuilderPlanReader.Cut(context.Refs.InText(option.Label), 80), Detail: BuilderPlanReader.Cut(context.Refs.InText(option.Detail), 160), Index: index + 1))
            .Where(option => option.Label is not null)
            .Select(option => new AgentRequestOption(option.Index.ToString(CultureInfo.InvariantCulture), option.Label!, option.Detail))
            .ToList();
        var questionKind = asked.Kind switch
        {
            "amount" => AgentRequestQuestionKind.Amount,
            "date" => AgentRequestQuestionKind.Date,
            "file" => AgentRequestQuestionKind.File,
            _ => options.Count > 1 ? AgentRequestQuestionKind.Choice : AgentRequestQuestionKind.Text,
        };
        return BuilderTurn.Ask(state, BuilderAnswered.Propose(
            new AgentRequestQuestion(text, questionKind, AgentRequestQuestionPurpose.Detail)
            {
                Options = questionKind == AgentRequestQuestionKind.Text ? [] : options,
                AllowText = true,
                Topics = topics,
            },
            context.Abilities.Answered, context.Places));
    }

    // The app lists the houses by itself, with their pictures: options are only for when there are few to choose from.
    private static IReadOnlyList<AgentRequestOption> OptionsOf(AgentRequestNameKind kind, IReadOnlyList<AgentRequestName> among) =>
        among.Count > BuilderDirectory.MaxFound && kind == AgentRequestNameKind.House
            ? []
            : [.. among.Take(BuilderDirectory.MaxFound).Select(name => new AgentRequestOption(name.Id!, name.Label))];

    private static AgentRequestQuestionKind KindOf(AgentRequestNameKind kind, bool hasOptions) => kind switch
    {
        AgentRequestNameKind.House => AgentRequestQuestionKind.Property,
        AgentRequestNameKind.Booking => hasOptions ? AgentRequestQuestionKind.Choice : AgentRequestQuestionKind.Text,
        _ => AgentRequestQuestionKind.Person,
    };

    private static BuilderTurn AskInTheirWords(AgentRequestState state, string text, string stage)
    {
        BuilderQuestionStages.Asked(stage);
        return BuilderTurn.AskAgain(state.CountingAQuestion(), AgentBuilderTexts.Of(text));
    }

    private async Task<BuilderTurn> ComposeAsync(BuilderContext context, Understanding said, CancellationToken ct)
    {
        var state = context.State;
        var composition = await composer.ComposeAsync(context, said, state.Proposal, ct);
        var result = composition.Result;
        switch (result.Outcome)
        {
            case AgentFlowCompositionOutcome.OutOfCredit:
                return BuilderTurn.TryLater(state, BuilderFailure.OutOfCredit);
            case AgentFlowCompositionOutcome.Unavailable:
                return BuilderTurn.TryLater(state, BuilderFailure.Unavailable);
            case AgentFlowCompositionOutcome.NotPossible:
                return Stopped(context, result.Gap!, "composition");
            case AgentFlowCompositionOutcome.NeedsAnswer:
                return Ask(context, composition.Question!, said.Functions, BuilderQuestionStages.Compose);
            case AgentFlowCompositionOutcome.Invalid:
                return context.MayAsk(options.Value)
                    ? AskInTheirWords(state, "AskOtherWords", BuilderQuestionStages.Compose)
                    : Stopped(context, new AgentRequestGap(AgentBuilderTexts.Of("GapTitle"), AgentBuilderTexts.Of("GapInvalidDetail"), null), "invalid");
            case AgentFlowCompositionOutcome.AlreadyDone:
                return new BuilderTurn(state with { Match = result.Change, Proposal = null }, AgentRequestStatus.Match);
        }

        var proposal = result.Proposal!;
        if (context.Abilities.HasSkill)
        {
            state = state with { Learning = (state.Learning ?? new AgentRequestLearning()).After(proposal, state.Proposal is null, result.Refused, result.Tokens) };
            context = context with { State = state };
        }

        if (result.Conflict is { } conflict)
            return Conflicts(context, composition, proposal, conflict);

        if (result.Change is { } change)
        {
            if (context.Flows.First(flow => flow.Flow.Id == change.FlowId) is { CanEdit: false } theirs)
                return BuilderTurn.Stop(state, SomebodyElses(theirs));

            state = Said(state with { Proposal = proposal, Match = change }, proposal);

            // Who opened the flow to change it already knows which one it is: what comes next is the draft, not «there is already one».
            return new BuilderTurn(state, state.Place.FlowId == change.FlowId ? AgentRequestStatus.Proposal : AgentRequestStatus.Match);
        }

        return new BuilderTurn(Said(state with { Proposal = proposal }, proposal), AgentRequestStatus.Proposal);
    }

    internal static AgentRequestState Said(AgentRequestState state, AgentRequestProposal proposal) =>
        state.Said(AgentRequestMessage.Casazen, proposal.Words)
            .Said(AgentRequestMessage.Casazen, proposal.Definition.Steps.Any(step => step.Kind == AgentStepKind.Agent) ? string.Empty : AgentBuilderTexts.Of("NoAgentNeeded"));

    private static BuilderTurn Conflicts(BuilderContext context, BuilderComposition composition, AgentRequestProposal proposal, AgentRequestMatch conflict)
    {
        if (context.Flows.First(flow => flow.Flow.Id == conflict.FlowId) is { CanEdit: false } theirs)
            return BuilderTurn.Stop(context.State, SomebodyElses(theirs));

        var question = new AgentRequestQuestion(
            BuilderPlanReader.Cut(context.Refs.InText(composition.Question?.Text), 200) ?? AgentBuilderTexts.Of("ConflictQuestion"), AgentRequestQuestionKind.Choice, AgentRequestQuestionPurpose.Conflict)
        {
            Options =
            [
                new AgentRequestOption(BuilderKeys.Keep, conflict.Name, AgentBuilderTexts.Of("ConflictKeep")),
                new AgentRequestOption(BuilderKeys.New, AgentBuilderTexts.Of("ConflictNew"), AgentBuilderTexts.Of("ConflictNewDetail", conflict.Name)),
            ],
        };
        return BuilderTurn.Ask(context.State with { Proposal = proposal, Match = conflict }, question);
    }

    internal static AgentRequestGap SomebodyElses(AgentFlowView flow)
    {
        var owner = flow.People.GetValueOrDefault(flow.Flow.OwnerUserId);
        return owner is null
            ? new AgentRequestGap(AgentBuilderTexts.Of("GapNotYoursTitle", flow.Flow.Name), AgentBuilderTexts.Of("GapNotYoursDetailNoName"), AgentBuilderTexts.Of("GapNotYoursAskNoName")) { OwnersFlowId = flow.Flow.Id }
            : new AgentRequestGap(AgentBuilderTexts.Of("GapNotYoursTitle", flow.Flow.Name), AgentBuilderTexts.Of("GapNotYoursDetail", owner), AgentBuilderTexts.Of("GapNotYoursAsk", owner)) { OwnersFlowId = flow.Flow.Id };
    }

    private async Task<BuilderTurn> ActAsync(BuilderContext context, Guid requestId, Understanding said, CancellationToken ct)
    {
        if (context.Abilities.Tools.Count == 0)
            return said.Page is { } page ? Open(context, page, said.Reply) : Lacks(context, said);

        var needed = FunctionsOf(context, said);
        var begins = context.State.Turns.Count == 0;
        context = context with
        {
            State = context.State with { Functions = [.. context.State.Functions.Union(needed, StringComparer.Ordinal)], IsOneCall = said.Once, SeenAt = begins ? null : context.State.SeenAt },
        };
        return Read(context, await actions.GoOnAsync(context, requestId, context.WishOf(said), ct), didSomething: false, null);
    }

    private BuilderTurn Read(BuilderContext context, BuilderWork work, bool didSomething, string? url)
    {
        var state = work.State;
        if (work.Gap is { } gap)
            return Stopped(context with { State = state }, gap, "data");
        if (work.WaitsForThePerson)
            return new BuilderTurn(state with { Proposal = null }, AgentRequestStatus.Asking);
        if (work.SeeAt is { } seen)
        {
            return BuilderTurn.Finish(
                state.Said(AgentRequestMessage.Casazen, work.Why is { Length: > 0 } why ? AgentBuilderTexts.Of("ActionSetRightThere", why) : AgentBuilderTexts.Of("ActionSeeThere")),
                new AgentRequestResult(AgentRequestResultKind.Navigation, AgentBuilderTexts.Of("ResultSeeThere"), Url: seen));
        }
        if (work.Answer is not { } answer)
            return BuilderTurn.TryLater(state, work.Failure);

        context = context with { State = state };
        var words = context.Refs.InText(answer.Text);
        switch (answer.Status)
        {
            case ActionAnswer.Ask when answer.Question is { } question && context.MayAsk(options.Value):
                return Ask(context, question, state.Functions, BuilderQuestionStages.Act);
            case ActionAnswer.OpenPage when answer.Page is { } page:
                return Open(context, page, answer.Text);
            case ActionAnswer.Cannot or ActionAnswer.OpenPage or ActionAnswer.Ask:
                return Stopped(context, BuilderGaps.From(answer.Lacking ?? new SaidLack(null, words, null, null), context), "action");
            // The person gave up while a function was still asking, or waiting for the yes.
            case ActionAnswer.Done when state.Form is not null:
                return BuilderTurn.Finish(
                    state.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("ActionNotDone")), new AgentRequestResult(AgentRequestResultKind.Action, AgentBuilderTexts.Of("ResultNothing")));
            case ActionAnswer.Done when didSomething || BuilderActions.HasSuccessfulWrite(context, state):
                return Did(state.Said(AgentRequestMessage.Casazen, words is { Length: > 0 } ? words : AgentBuilderTexts.Of("ActionDone")), url);
            case ActionAnswer.Done when !string.IsNullOrWhiteSpace(words):
                return BuilderTurn.Finish(state.Said(AgentRequestMessage.Casazen, words), new AgentRequestResult(AgentRequestResultKind.Action, AgentBuilderTexts.Of("ResultAnswer")));
            default:
                return BuilderTurn.TryLater(state, BuilderFailure.Unusable);
        }
    }

    private static BuilderTurn Did(AgentRequestState state, string? url) => BuilderTurn.Finish(
        state.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("ActionEveryTime")), new AgentRequestResult(AgentRequestResultKind.Action, AgentBuilderTexts.Of("ResultAction"), Url: url));

    private BuilderTurn Open(BuilderContext context, SaidPage page, string? reply)
    {
        var destination = BuilderNavigator.To(page, context);
        if (destination?.Result is { } result)
            return BuilderTurn.Finish(context.State.Said(AgentRequestMessage.Casazen, context.Refs.InText(reply) ?? string.Empty), result);
        if (destination?.Unknown is { } unknown)
        {
            BuilderQuestionStages.Asked(BuilderQuestionStages.Page);
            return BuilderTurn.Ask(context.State, WhichOne(context, unknown.Kind, unknown.Words.Length > 0 ? unknown.Words : unknown.Label, []));
        }

        if (destination?.Missing is { } missing)
            return Ask(context, new SaidQuestion(AgentBuilderTexts.Of($"Missing{missing}"), missing.ToString(), null), null, BuilderQuestionStages.Page);

        return Stopped(context, new AgentRequestGap(AgentBuilderTexts.Of("GapPermissionTitle"), AgentBuilderTexts.Of("GapPageDetail"), null), "page");
    }

    private async Task<BuilderTurn> RememberAsync(BuilderContext context, string sentence, AgentMemorySubjectView? chosen, CancellationToken ct)
    {
        var fact = context.Refs.InText(sentence) ?? string.Empty;
        var answer = await memory.HandleAsync(context.OrgId, context.UserId, RememberThat + fact, new AgentMemoryPlace(context.State.Place.PropertyId, chosen), ct);
        var state = context.State;
        switch (answer.Outcome)
        {
            case AgentMemoryRequestOutcome.Saved:
                return BuilderTurn.Finish(state.Said(AgentRequestMessage.Casazen, fact), new AgentRequestResult(AgentRequestResultKind.Action, AgentBuilderTexts.Of("MemorySaved")));
            case AgentMemoryRequestOutcome.Conflict:
                return BuilderTurn.Finish(
                    state.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("MemoryConflict")),
                    new AgentRequestResult(AgentRequestResultKind.Navigation, AgentBuilderTexts.Of("MemoryConflictTitle"), Url: AgentPages.Memory));
            case AgentMemoryRequestOutcome.InSettings when answer.Memory?.Setting is { } setting:
                return BuilderTurn.Finish(
                    state.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("MemoryInSettings")),
                    new AgentRequestResult(AgentRequestResultKind.Navigation, AgentBuilderTexts.Of("MemoryInSettingsTitle"), Url: setting.Url));
            case AgentMemoryRequestOutcome.AskWhich:
                return BuilderTurn.Ask(state, new AgentRequestQuestion(AgentBuilderTexts.Of("MemoryAbout"), AgentRequestQuestionKind.Choice, AgentRequestQuestionPurpose.Memory)
                {
                    Options = [.. answer.Choices.Select(choice => new AgentRequestOption($"{choice.Type}:{choice.Id:D}", choice.Label ?? choice.Type))],
                    Memory = fact,
                });
            case AgentMemoryRequestOutcome.Off:
                return Stopped(context, new AgentRequestGap(AgentBuilderTexts.Of("GapMemoryOffTitle"), AgentBuilderTexts.Of("GapMemoryOffDetail"), null), "memory off");
            default:
                return Stopped(context, new AgentRequestGap(AgentBuilderTexts.Of("GapMemoryTitle"), AgentBuilderTexts.Of("GapMemoryDetail"), null), "memory refused");
        }
    }

    private BuilderTurn Lacks(BuilderContext context, Understanding said) =>
        Stopped(context, BuilderGaps.From(said.Lacking ?? new SaidLack(null, null, null, null), context), "understanding");

    // This line is the request for the development: it names the function that is missing, and never the words of the person.
    private BuilderTurn Stopped(BuilderContext context, AgentRequestGap gap, string stage)
    {
        logger.LogInformation("CasaZen could not do what a request of org {OrgId} asks: function {MissingFunction}, stage {Stage}", context.OrgId, gap.Missing ?? "unknown", stage);
        if (context.Abilities.HasSkill)
            AgentMetrics.RequestEnded(BuilderOutcomes.NotPossible);
        return BuilderTurn.Stop(context.State, gap);
    }

    private static AgentRequestGap NotUnderstood() => new(AgentBuilderTexts.Of("GapUnclearTitle"), AgentBuilderTexts.Of("GapUnclearDetail"), null);

    private static bool SameWords(string left, string right) => SearchText.Fold(left) == SearchText.Fold(right);

    [GeneratedRegex(@"\b(?:valuta|currency)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WhichCurrency();

    [GeneratedRegex(@"\b(?:altr[oaie]|nuov[oaie]|divers[oaie]|another|other|new|different)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnotherOne();
}
