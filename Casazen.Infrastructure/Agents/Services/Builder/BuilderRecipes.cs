using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Routines.Services;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The recipe book of the Builder: common jobs of this trade, already written. A request that is one of them has nothing to compose, one that is almost one of them starts from it.
/// People never see the list: what they get is the draft of their own request, tried and confirmed like every other one.
/// </summary>
internal static partial class BuilderRecipes
{
    private const string Step = "lavoro";
    private const string SeenStep = "visto";
    private const int Monday = 1;
    private const int Friday = 5;

    private static readonly string[] Languages = ["it", "en"];

    /// <param name="Write">Its flow in one language. What it needs is read from the flow itself: there is nothing to declare twice.</param>
    private const string Strategy = "revenue.strategy";
    private const string Outlook = "calendar.outlook";
    private const string PrepareCampaign = "marketing.prepare_campaign";

    private sealed record Recipe(string Key, string Texts, Func<RecipeWords, BuilderAbilities, Written?> Write);

    private sealed record Written(AgentFlowDefinition Definition, IReadOnlyList<AgentScriptDraft> Scripts, IReadOnlyList<AgentRoutineDraft> Routines);

    private sealed record RecipeWords(string Texts, string Language)
    {
        public string this[string part] => BuilderRecipeTexts.Get($"{Texts}{part}", Language);

        public AgentFlowText Both(string part) => new(BuilderRecipeTexts.Get($"{Texts}{part}", Languages[0]), BuilderRecipeTexts.Get($"{Texts}{part}", Languages[1]));
    }

    private static readonly IReadOnlyList<Recipe> All =
    [
        Routine("arrival-directions", "ArrivalInstructions", RoutineEventType.BeforeCheckin, 1, words => [Message(words)]),
        Routine("check-in-reminder", "CheckInReminder", RoutineEventType.BeforeCheckin, 2, words => [Message(words)]),
        Routine("departure-reminder", "DepartureReminder", RoutineEventType.BeforeCheckout, 1, words => [Message(words)]),
        Routine("review-invitation", "ReviewInvitation", RoutineEventType.AfterCheckout, 1, _ => [Action(RoutineActionType.RequestReview)]),
        Routine("stay-check", "StayCheck", RoutineEventType.AfterCheckin, 1, words => [Message(words)]),
        Routine("late-cleaning-alert", "LateCleaningAlert", RoutineEventType.CleaningOverdue, null, _ => [Action(RoutineActionType.NotifyTeam), Action(RoutineActionType.NotifyStaff)]),
        Routine("cancellation-alert", "CancellationAlert", RoutineEventType.BookingCanceled, null, words => [Action(RoutineActionType.NotifyTeam), Task(words)]),
        Routine("documents-check-task", "DocumentsCheckTask", RoutineEventType.OnlineCheckinCompleted, null, words => [Task(words)]),
        Routine("failed-payment-alert", "FailedPaymentAlert", RoutineEventType.PaymentFailed, null, words => [Action(RoutineActionType.NotifyTeam), Task(words)]),
        Routine("owner-new-booking", "OwnerNewBooking", RoutineEventType.BookingConfirmed, null, _ => [Action(RoutineActionType.NotifyOwner)]),
        Routine("linen-task", "LinenTask", RoutineEventType.BeforeCheckin, 1, words => [Task(words)]),
        Routine("house-check-task", "HouseCheckTask", RoutineEventType.CheckoutOccurred, null, words => [Task(words)]),
        Routine("extra-request-alert", "ExtraRequestAlert", RoutineEventType.ExtraRequested, null, _ => [Action(RoutineActionType.NotifyTeam)]),
        Routine("review-answer-task", "ReviewAnswerTask", RoutineEventType.ReviewReceived, null, words => [Task(words, dueInDays: 2)]),
        Script("silent-suppliers", "SilentSuppliers", At("18:00"), SilentSuppliers, ["supplier.requests", "supplier.remind"]),
        Script("weekly-supplier-payments", "WeeklySupplierPayments", At("09:00", Friday), SupplierPayments, ["supplier.requests", "supplier.payment.prepare"]),
        Priced("empty-nights-discount", "EmptyNightsDiscount", EmptyNights, ["calendar.availability", PricingProposeTool.Name, PricingApplyTool.Name], PricingApplyTool.Name),
        Priced("full-house-raise", "FullHouseRaise", FullHouses, ["properties.list", Outlook, PricingProposeTool.Name, PricingApplyTool.Name], PricingApplyTool.Name),
        Script("fill-gaps", "FillGaps", At("08:00", Monday), FillGaps, ["properties.list", "calendar.propose_rules", "calendar.apply_rules"], ["calendar.apply_rules"]),
        Script("event-invitation", "EventInvitation", At("08:00", Monday), EventInvitation, [Strategy, Outlook, "marketing.audiences", PrepareCampaign]),
        new("quiet-weeks-campaign", "QuietWeeksCampaign", (words, _) => ScriptOf(
            words, At("08:00", Monday), QuietWeeks.Replace("SAY", InBoth(words), StringComparison.Ordinal),
            ["properties.list", Outlook, "marketing.campaigns", "marketing.audiences", PrepareCampaign], [], string.Empty)),
        Script("free-night-offer", "FreeNightOffer", Before("beforeCheckin", 48), FreeNight, [StayCheckChangeTool.Name, StayOfferChangeTool.Name]),
        // CasaZen reads the receipts from the portal once a day, in the morning, and has no event for one that arrives: the flow looks after that hour.
        Script("file-alloggiati-receipts", "FileAlloggiatiReceipts", At("09:00"), FileReceipts, ["compliance.proof.attach"]),
        new("week-arrivals", "WeekArrivals", (words, _) => Shown(words, At("08:00", Monday), Arrivals.Replace("GUESTS", words["Guests"], StringComparison.Ordinal), ["bookings.arrivals"])),
        new("week-finished-jobs", "WeekFinishedJobs", (words, _) => Shown(words, At("18:00", Friday), FinishedJobs.Replace("KINDS", words["Kinds"], StringComparison.Ordinal), ["supplier.requests", "properties.list"])),
        new("missing-photos", "ClosedWithoutPhotos", (words, _) => Shown(words, On("activityCompleted"), MissingPhotos.Replace("MISSING", words["Missing"], StringComparison.Ordinal), ["cleaning.proof"])),
    ];

    /// <summary>The ones this person could switch on today: with one function, start or action they cannot have, a recipe would only end in a no.</summary>
    public static IReadOnlyList<BuilderReadyFlow> Of(BuilderAbilities abilities, string language)
    {
        var allowed = abilities.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var ready = new List<BuilderReadyFlow>();
        foreach (var recipe in All)
        {
            if (recipe.Write(new RecipeWords(recipe.Texts, language), abilities) is { } written
                && written.Definition.Steps.All(step => abilities.Kinds.Contains(step.Kind) && step.Tools.All(allowed.Contains))
                && AgentFlowDefinitionValidator.Validate(written.Definition, abilities.Vocabulary).Count == 0)
            {
                ready.Add(new BuilderReadyFlow(
                    recipe.Key, BuilderRecipeTexts.Get($"{recipe.Texts}Name", language), written.Definition.Goal!.Text, written.Definition, written.Scripts)
                {
                    Origin = BuilderReadyOrigin.Recipe,
                    Routines = written.Routines,

                    // A request comes in the language of the person, which is not always the one of the app.
                    Asked = string.Join(' ', Languages.SelectMany(each => new[] { "Name", "Asked" }.Select(part => BuilderRecipeTexts.Get($"{recipe.Texts}{part}", each)))),
                });
            }
        }

        return ready;
    }

    public static IReadOnlyList<string> Keys { get; } = [.. All.Select(recipe => recipe.Key)];

    // Read like the ones a model writes: an action or a start that is switched off takes away the recipe, and not a part of it.
    private static Recipe Routine(string key, string texts, RoutineEventType start, int? days, Func<RecipeWords, object[]> actions) => new(key, texts, (words, abilities) =>
    {
        if (abilities.Routine is not { } may
            || RoutineProposalPrompt.Read(AgentJson.ToElement(new { name = words["Name"], summary = words["Does"], @event = start.ToString(), days, actions = actions(words) }), may) is not { } routine)
        {
            return null;
        }

        var step = new AgentFlowStep { Key = Step, Kind = AgentStepKind.Routine, Name = words.Both("Name"), Routine = Guid.Empty.ToString("D") };
        return new Written(
            new AgentFlowDefinition { Goal = new AgentFlowGoal { Text = words["Does"] }, Steps = [step], Limits = new AgentFlowLimits(), Ask = [] }, [], [new AgentRoutineDraft(Step, routine)]);
    });

    private static Recipe Script(string key, string texts, AgentFlowTrigger start, string code, IReadOnlyList<string> functions, IReadOnlyList<string>? asks = null) =>
        new(key, texts, (words, _) => ScriptOf(words, start, code, functions, asks ?? [], string.Empty));

    // Who cannot read the revenue strategy, or has it switched off, gets the same flow with the usual numbers.
    private static Recipe Priced(string key, string texts, string code, IReadOnlyList<string> functions, string asks) => new(key, texts, (words, abilities) =>
        abilities.Find(Strategy) is null
            ? ScriptOf(words, At("08:00", Monday), code.Replace("STRATEGY", "{}", StringComparison.Ordinal), functions, [asks], string.Empty)
            : ScriptOf(words, At("08:00", Monday), code.Replace("STRATEGY", "casazen.revenue.strategy({})", StringComparison.Ordinal), [Strategy, .. functions], [asks], "Strategy"));

    private static Written ScriptOf(RecipeWords words, AgentFlowTrigger start, string code, IReadOnlyList<string> functions, IReadOnlyList<string> asks, string variant)
    {
        var definition = DefinitionOf(words, start, [ScriptStep(words, functions)], asks);
        return new Written(definition with { Goal = definition.Goal! with { Text = words[$"Does{variant}"] } }, [new AgentScriptDraft(Step, code, words[$"Explains{variant}"], functions)], []);
    }

    // The e-mail is written in the language of the organization, which is not always the one of who switches the flow on.
    private static string InBoth(RecipeWords words) => AgentJson.Serialize(new { it = In(words, Languages[0]), en = In(words, Languages[1]) });

    private static object In(RecipeWords words, string language) => new
    {
        subject = BuilderRecipeTexts.Get($"{words.Texts}Subject", language),
        text = BuilderRecipeTexts.Get($"{words.Texts}Text", language),
    };

    private static AgentFlowDefinition DefinitionOf(RecipeWords words, AgentFlowTrigger start, IReadOnlyList<AgentFlowStep> steps, IReadOnlyList<string> asks) => new()
    {
        Goal = new AgentFlowGoal { Text = words["Does"], Checks = [AgentFlowPlanner.StepsCompletedCheck] },
        Triggers = [start],
        Steps = steps,
        Limits = new AgentFlowLimits(),
        Ask = [AgentReasons.ToolAmountOverLimit, .. asks],
    };

    private static AgentFlowStep ScriptStep(RecipeWords words, IReadOnlyList<string> functions) =>
        new() { Key = Step, Kind = AgentStepKind.Script, Name = words.Both("Name"), Script = Step, Tools = functions };

    private static AgentFlowTrigger At(string time, params int[] days) => new() { Kind = AgentTriggerKind.Schedule, Time = time, Days = days };

    private static AgentFlowTrigger On(string name) => new() { Kind = AgentTriggerKind.Event, Event = name };

    private static AgentFlowTrigger Before(string name, int hours) => On(name) with { OffsetHours = hours };

    private static object Action(RoutineActionType type) => new { type = type.ToString() };

    private static object Message(RecipeWords words) => new { type = nameof(RoutineActionType.MessageToGuest), body = words["Message"], language = words.Language };

    private static object Task(RecipeWords words, int? dueInDays = null) => new { type = nameof(RoutineActionType.CreateActivity), text = words["Task"], dueInDays };
}
