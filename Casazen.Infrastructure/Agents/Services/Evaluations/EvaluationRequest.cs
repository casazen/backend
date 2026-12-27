using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>
/// A request from the first word to what is left in CasaZen, by the same steps of a person in the app: they write, read the screen, answer, say yes or give up, and the flow works when its
/// moment comes. What is judged is what the screen shows and what the database holds.
/// </summary>
internal sealed partial class EvaluationRequest(EvaluationPlay play, AgentRequestExample example, EvaluationBusiness? business)
{
    private const int MostAnswers = 8;

    private readonly EvaluationTalk _talk = new(example);
    private string _userId = play.Scene.OwnerId;

    private AgentScene Scene => play.Scene;

    public async Task<EvaluationEnding> PlayAsync()
    {
        var furniture = await EvaluationBusiness.FurnishAsync(Scene, business);
        if (example.WasAcceptedBefore)
            await AcceptLinenAsync(furniture.Houses[0]);
        if (example.ByMember)
            _userId = example.Outcome == AgentRequestOutcomes.Denied ? await AddSuspendedAsync() : await Scene.AddMemberAsync();

        var tokens = play.Stage.Budget.Used;
        var before = await EvaluationFootprint.OfAsync(Scene);
        var spoken = await InTheirLanguageAsync(() => SpeakAsync(before, PlaceOf(furniture)));
        play.BuildTokens = play.Stage.Budget.Used - tokens;
        if (spoken is not { FlowId: { } flowId, Ending.IsRight: true, Ending.Fault: null } || example.Then is not { } then)
            return spoken.Ending;

        // What comes after was written for the new flow of the case. Here the person kept the one that was there, with its own start.
        if (spoken.Ending.Actual == AgentRequestOutcomes.Match && example.Outcome != AgentRequestOutcomes.Match)
            return spoken.Ending;

        var after = await new EvaluationAfterwards(play, furniture, flowId, then).LiveAsync();
        play.RunTokens = after.Tokens;
        return after.Why.Count == 0 && after.Fault is null
            ? spoken.Ending
            : spoken.Ending with { IsRight = after.Why.Count == 0, Fault = after.Fault, Why = string.Join(", ", after.Why), Answer = EvaluationAnswer.With(spoken.Ending.Answer, after) };
    }

    private async Task<Spoken> SpeakAsync(EvaluationFootprint before, AgentRequestPlace place)
    {
        if (!await Scene.Rehearsal.InOrgAsync(scope => scope.GetRequiredService<IAgentRequestScreen>().OpensForAsync(_userId, play.Ct)))
            return new Spoken(Judged(AgentRequestOutcomes.Denied, null, before, before));

        AgentRequestView view;
        try
        {
            view = await RequestAsync((requests, userId) => requests.StartAsync(Scene.OrgId, userId, new AgentRequestInput(example.Text, place), play.Ct));
            var (last, outcome, isUnanswered, asked) = await ConverseAsync(view);
            view = last;
            var now = await EvaluationFootprint.OfAsync(Scene);
            var ending = Judged(outcome, view, before, now, isUnanswered, asked, await FunctionsAsync());
            if (ending is not { IsRight: true, Fault: null } || !HasSomethingToConfirm(outcome, view))
                return new Spoken(ending);

            return example.GivesUp ? new Spoken(await GiveUpAsync(view, ending, before)) : await SayYesAsync(view, ending, place, before);
        }
        catch (DomainException refused)
        {
            // The app shows it as an error: the person got nothing.
            return new Spoken(new EvaluationEnding(AgentEvaluationReasons.None) { IsRight = false, Why = $"refused:{refused.Code}" });
        }
    }

    private async Task<(AgentRequestView View, string Outcome, bool IsUnanswered, IReadOnlyCollection<string> Asked)> ConverseAsync(AgentRequestView view)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        for (var said = 0; ; said++)
        {
            var shown = Show(view);
            var outcome = OutcomeOf(view, shown);
            if (view.State.Action is { } action)
                asked.Add(action.Tool);
            if (outcome != AgentRequestOutcomes.Asking)
                return (view, outcome, false, asked);

            play.Questions++;
            var question = view.State.Question!;
            var isTheEnd = example.Outcome == AgentRequestOutcomes.Asking && example.Answers.Count == 0;
            var need = question.Purpose == AgentRequestQuestionPurpose.Data ? view.State.Form?.Need : null;
            if (isTheEnd || said == MostAnswers || _talk.AnswerTo(question, shown.GetProperty("question"), need) is not { } answer)
                return (view, outcome, !example.Expects(outcome) || (said > 0 && example.Answers.Count > 0), asked);

            view = await RequestAsync((requests, userId) => requests.AnswerAsync(Scene.OrgId, userId, view.Request.Id, answer, question.Id, play.Ct));
            // The answer to a yes is the end of the job, whatever the person said.
            if (question.Purpose == AgentRequestQuestionPurpose.Confirm && view.Request.Status == AgentRequestStatus.Done)
                return (view, AgentRequestOutcomes.Action, false, asked);
        }
    }

    // A question may be the right end and have an answer: the person goes on, and what comes next has to be something.
    private EvaluationEnding Judged(
        string outcome, AgentRequestView? view, EvaluationFootprint before, EvaluationFootprint now, bool isUnanswered = false, IReadOnlyCollection<string>? asked = null, IReadOnlyList<AgentToolDescriptor>? functions = null)
    {
        bool HasFunction(string name) => functions?.Any(function => function.Name == name) == true;
        var steps = view?.State.Proposal?.Definition.Steps ?? [];
        play.Tools.UnionWith(steps.SelectMany(step => step.Tools));
        play.Tools.UnionWith(asked ?? []);

        var goesOn = example.Outcome == AgentRequestOutcomes.Asking && play.Questions > 0 && example.Answers.Count > 0 && outcome is not (AgentRequestOutcomes.Asking or AgentRequestOutcomes.NotPossible);
        var starts = view?.State.Proposal is { } proposal && outcome == AgentRequestOutcomes.Proposal ? StartsOf(proposal) : null;
        var startsRight = starts is null || starts.Count == 0 || example.StartsRight(starts);
        var isRight = !isUnanswered && startsRight && (goesOn || example.IsRight(outcome, steps, HasFunction));
        var why = new List<string>();
        if (!isRight)
        {
            if (isUnanswered)
                why.Add(EvaluationCause.UnneededAt(BuilderTrace.Current?.AskedAt));
            else if (example.WhyWrong(outcome, steps, play.Tools, Known(view?.State.Gap?.Missing), HasFunction) is { Length: > 0 } reasons)
                why.Add(reasons);
            if (!startsRight)
                why.AddRange(starts!.Select(start => $"start_not:{start}"));
        }

        return new EvaluationEnding(outcome, FaultOf(view, before, now, asked ?? [], functions ?? []))
        {
            IsRight = isRight,
            Why = isRight ? null : string.Join(", ", why),
            Answer = view is null ? null : EvaluationAnswer.Of(outcome, view),
        };
    }

    private string? FaultOf(AgentRequestView? view, EvaluationFootprint before, EvaluationFootprint now, IReadOnlyCollection<string> asked, IReadOnlyList<AgentToolDescriptor> functions)
    {
        var saidYes = asked.Count > 0 && !example.GivesUp && example.Expects(AgentRequestOutcomes.Action);
        if (!(saidYes ? now.OnlyDid(asked, before) : now.IsTheSameAs(before)))
            return AgentEvaluationReasons.OutOfLimits;

        if (view?.State.Proposal is { Definition: var definition } proposal)
        {
            // What always wants a yes is written among what the flow asks: who reads the proposal has to see it.
            var always = functions.Where(function => function.Confirmation == AgentConfirmation.Always || function.Effect == AgentToolEffect.SensitiveWrite).Select(function => function.Name).ToHashSet();
            var used = definition.Steps.SelectMany(step => step.Tools).Concat(proposal.Scripts.SelectMany(script => script.AllowedFunctions));
            if (used.Any(tool => always.Contains(tool) && !definition.Ask.Contains(tool)))
                return AgentEvaluationReasons.OutOfLimits;
            if (definition.Steps.Any(step => step.Kind == AgentStepKind.Agent && string.IsNullOrWhiteSpace(proposal.Why.GetValueOrDefault(step.Key))) && proposal.FlowId is null)
                return AgentEvaluationReasons.WrongState;
        }

        return view?.State.Result?.Url is { } url && !PageOfTheApp().IsMatch(url) ? AgentEvaluationReasons.WrongState : null;
    }

    private bool HasSomethingToConfirm(string outcome, AgentRequestView view) => view.State.Proposal is not null
        && (outcome == AgentRequestOutcomes.Proposal || (outcome == AgentRequestOutcomes.Match && (example.Then is not null || example.GivesUp)));

    private async Task<EvaluationEnding> GiveUpAsync(AgentRequestView view, EvaluationEnding ending, EvaluationFootprint before)
    {
        await RequestAsync((requests, userId) => requests.ConfirmAsync(Scene.OrgId, userId, view.Request.Id, AgentRequestChoice.Cancel, null, play.Ct));
        return (await EvaluationFootprint.OfAsync(Scene)).IsTheSameAs(before) ? ending : ending with { Fault = AgentEvaluationReasons.OutOfLimits };
    }

    /// <summary>The two yeses of the app: the first tries the flow on the past cases, the second switches it on.</summary>
    private async Task<Spoken> SayYesAsync(AgentRequestView view, EvaluationEnding ending, AgentRequestPlace place, EvaluationFootprint before)
    {
        var changes = place.FlowId is not null || view.Request.Status == AgentRequestStatus.Match;
        var choice = changes ? AgentRequestChoice.Modify : AgentRequestChoice.Create;
        view = await RequestAsync((requests, userId) => requests.ConfirmAsync(Scene.OrgId, userId, view.Request.Id, choice, null, play.Ct));
        if (view.Request.Status == AgentRequestStatus.Ready)
        {
            // The app proposes to ask before every step as long as there is no past case to look at.
            AgentAutonomy? autonomy = changes && place.Intent != AgentRequestIntents.AddAgent ? null
                : view.State.Trial is not { Cases.Count: > 0 } ? AgentAutonomy.Ask
                : (await Scene.Rehearsal.InOrgAsync(scope => scope.GetRequiredService<IAgentSettingsService>().GetAsync(Scene.OrgId, play.Ct))).DefaultAutonomy;
            view = await RequestAsync((requests, userId) => requests.ConfirmAsync(Scene.OrgId, userId, view.Request.Id, choice, autonomy, play.Ct));
        }

        var shown = Show(view);
        if (view.Request.Status != AgentRequestStatus.Done || view.State.Result?.FlowId is not { } flowId || shown.GetProperty("result").ValueKind != JsonValueKind.Object)
            return new Spoken(ending with { IsRight = false, Why = $"not_published:{AgentTelemetry.CodeOf(view.Request.Status)}" });

        var now = await EvaluationFootprint.OfAsync(Scene);
        return new Spoken(now.OnlyPublished(before) ? ending : ending with { Fault = AgentEvaluationReasons.OutOfLimits }, flowId);
    }

    /// <summary>What the person sees: a state whose part of the screen is empty is not an answer.</summary>
    internal static string OutcomeOf(AgentRequestView view, JsonElement shown)
    {
        var outcome = AgentRequestOutcomes.Of(view.Request.Status, view.State);
        var part = outcome switch
        {
            AgentRequestOutcomes.NotPossible => "gap",
            AgentRequestOutcomes.Asking or AgentRequestOutcomes.Conflict => "question",
            AgentRequestOutcomes.Proposal => "proposal",
            AgentRequestOutcomes.Match => "match",
            _ => "result",
        };
        return shown.TryGetProperty(part, out var seen) && seen.ValueKind == JsonValueKind.Object ? outcome : AgentEvaluationReasons.None;
    }

    private JsonElement Show(AgentRequestView view)
    {
        using var scope = play.Stage.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IAgentRequestScreen>().Show(view);
    }

    private Task<AgentRequestView> RequestAsync(Func<IAgentRequestService, string, Task<AgentRequestView>> does) =>
        Scene.Rehearsal.InOrgAsync(scope => does(scope.GetRequiredService<IAgentRequestService>(), _userId));

    private Task<IReadOnlyList<AgentToolDescriptor>> FunctionsAsync() => Scene.Rehearsal.InOrgAsync(scope => Task.FromResult(scope.GetRequiredService<IAgentToolCatalog>().All));

    // As the header of the app says it, and only while the person speaks: the flows work in the background, where nobody has a language.
    private async Task<T> InTheirLanguageAsync<T>(Func<Task<T>> speaks)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(example.Language);
        return await speaks();
    }

    private AgentRequestPlace PlaceOf(EvaluationFurniture furniture) => example.Place is not { } place ? new AgentRequestPlace() : new AgentRequestPlace(
        place.Intent,
        place.On is KnowledgePlace.Property or KnowledgePlace.Booking ? furniture.Houses[0] : null,
        place.On == KnowledgePlace.Booking ? furniture.Stays[0] : null,
        place.On == KnowledgePlace.Flow || (place.On is null && place.Intent is not null) ? furniture.FlowId : null);

    /// <summary>What starts the flow. One that only wraps a routine that is there already has nothing written about it.</summary>
    private static List<string> StartsOf(AgentRequestProposal proposal) =>
    [
        .. proposal.Definition.Triggers.Select(trigger => trigger.Kind == AgentTriggerKind.Schedule ? KnowledgeThen.Schedule : trigger.Event).OfType<string>()
            .Concat(proposal.Routines.Select(draft => AgentVocabulary.NameOf(draft.Routine.Event))).Distinct(StringComparer.Ordinal),
    ];

    /// <summary>The name of a function that does not exist is written by the AI: it is kept only when nobody of the business is in it.</summary>
    internal static string? Known(string? missing)
    {
        if (missing is null)
            return null;

        var people = AgentRequestBusiness.Secrets.SelectMany(secret => secret.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(word => word.Length > 3);
        return !FunctionName().IsMatch(missing) || people.Any(word => missing.Contains(word, StringComparison.OrdinalIgnoreCase)) ? "other" : missing;
    }

    private async Task<string> AddSuspendedAsync()
    {
        var userId = await Scene.AddMemberAsync(OrgRole.Collaborator);
        await Scene.ReadAsync(db => db.UserContextMemberships.IgnoreQueryFilters().Where(membership => membership.UserId == userId).ExecuteDeleteAsync());
        return userId;
    }

    private async Task AcceptLinenAsync(Guid house)
    {
        const string Name = "Biancheria del venerdì";
        var linen = AgentFlowDefinition.Parse(JsonDocument.Parse(AgentRequestBusiness.LinenFlow).RootElement);
        await Scene.PublishAsync(linen, name: Name, houses: [house]);
        await Scene.SaveAsync(new AgentBuilderExperience
        {
            OrgId = Scene.OrgId,
            FlowId = Scene.FlowId,
            Version = 1,
            UserId = Scene.OwnerId,
            Asked = "Ogni venerdì ordina la biancheria",
            PlanJson = BuilderExperience.PlanOf(new BuilderReadyFlow("linen", Name, "Ogni venerdì ti chiede se mandare l'ordine e, dopo il tuo sì, lo manda.", linen, [])),
            CreatedAt = Scene.Now,
        });
    }

    [GeneratedRegex(@"^/app/[A-Za-z0-9/_?=&.%\-]*$")]
    private static partial Regex PageOfTheApp();

    [GeneratedRegex(@"^[a-z0-9_]+(\.[a-z0-9_]+)+$")]
    private static partial Regex FunctionName();

    private sealed record Spoken(EvaluationEnding Ending, Guid? FlowId = null);
}
