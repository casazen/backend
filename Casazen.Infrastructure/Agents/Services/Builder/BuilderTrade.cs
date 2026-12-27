using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Where the work of a stay belongs, in the order in which it happens.</summary>
internal enum BuilderPhase
{
    Booking,
    Arrival,
    Stay,
    Departure,
    Cleaning,
    Compliance,
    Accounting,
}

/// <summary>A moment of a stay: some hours after its arrival or its departure, before them when negative.</summary>
internal readonly record struct BuilderMoment(string Anchor, int Hours)
{
    public bool IsBeforeArrival => Anchor == AgentDeadlineAnchors.CheckIn && Hours < 0;

    public bool IsBeforeDeparture => Anchor == AgentDeadlineAnchors.CheckIn ? Hours <= 0 : Hours < 0;

    /// <summary>A departure is always later than its arrival, but how much before it a moment may be nobody knows: only what is close to it is surely after the arrival.</summary>
    public bool IsAfterArrival => Anchor == AgentDeadlineAnchors.CheckIn ? Hours >= 0 : Hours > -BuilderTrade.ShortestStayHours;
}

/// <summary>
/// What the work around a stay needs and when it is too late for it. The terms are the ones the rest of CasaZen works with: here they are only put in order, to find in a plan the mistakes
/// that somebody of the trade would not make.
/// </summary>
internal static partial class BuilderTrade
{
    public const string PaidBeforeCheck = "trade.paid_before_check";
    public const string ReadyBeforeClean = "trade.ready_before_clean";
    public const string WrongStay = "trade.wrong_stay";
    public const string StartTooLate = "trade.start_too_late";
    public const string MessageAfterArrival = "trade.message_after_arrival";
    public const string ReviewBeforeDeparture = "trade.review_before_departure";
    public const string ReportBeforeArrival = "trade.report_before_arrival";

    public const string PriceNotThere = "trade.price_not_there";

    public const string PaymentNotWanted = "trade.payment_not_wanted";

    public const string PaymentNotAsked = "trade.payment_not_asked";

    public const string WorkChecked = "supplier.work_checked";
    public const string CleaningCompleted = "cleaning.completed";
    public const string PreparePayment = "supplier.payment.prepare";
    public const string HouseNotice = "guests.send_house_notice";

    private const string PayingWord = @"\b(?:pag(?:a|are|ar\p{L}+|ament[oi]|hi|hiamo)|pay|pays|paying|payments?)\b";

    public const string AcceptOffer = "supplier.accept_offer";

    private const string AskProof = "cleaning.ask_proof";

    private const string PhotosPresent = "cleaning.photosPresent";
    private const string AtRisk = "cleaning.at_risk";
    private const string Proven = "compliance.proven";

    /// <summary>One night: from the check-in of a day to the check-out of the next.</summary>
    public static readonly int ShortestStayHours = 24 - HoursBetweenStays;

    /// <summary>How long after a departure a cleaning can still be asked for, when guests arrive on the same day.</summary>
    public static readonly int LatestCleaningHours = (int)(TimeSpan.FromHours(HoursBetweenStays) - TimeSpan.FromMinutes(CleaningSchedule.DefaultDurationMinutes) - CleaningCaseRules.ArrivalMargin).TotalHours;

    private static readonly string[] OtherStays = ["bookings.search", "bookings.list", "bookings.arrivals", "supplier.requests"];
    private static readonly string[] AskForCleaning = ["supplier.request", "supplier.replace"];
    private static readonly string[] AboutCleaning = ["supplier.request", "supplier.remind", "supplier.replace", "supplier.accept_offer", "supplier.decline_offer", HouseNotice];
    private static readonly string[] OtherDates = ["stays.check_change", "stays.offer_change"];
    private static readonly string[] ToGetIn = [MessageTemplateRenderer.AccessCodeVariable, MessageTemplateRenderer.CheckInMethodVariable, MessageTemplateRenderer.CheckInLinkVariable];

    public static bool IsAboutTrade(string code) => code.StartsWith("trade.", StringComparison.Ordinal);

    private static int HoursBetweenStays => (int)(BookingFlowRules.FallbackCheckInTime - BookingFlowRules.FallbackCheckOutTime).TotalHours;

    public static BuilderPhase? PhaseOf(string function) => function switch
    {
        _ when IsAboutCleaning(function) => BuilderPhase.Cleaning,
        _ when function is PreparePayment || function.StartsWith("owners.", StringComparison.Ordinal) => BuilderPhase.Accounting,
        _ when function.StartsWith("compliance.", StringComparison.Ordinal) || function.StartsWith("alloggiati.", StringComparison.Ordinal) || function.StartsWith("istat.", StringComparison.Ordinal) => BuilderPhase.Compliance,
        _ when function.StartsWith("stays.", StringComparison.Ordinal) || function is "bookings.create" or "bookings.quote" => BuilderPhase.Booking,
        _ when function is "guests.read_message" or "guests.reply" or "guests.requests" => BuilderPhase.Stay,
        _ => null,
    };

    /// <summary>The one thing of the trade that matters most for these functions, for the model to read before it writes. <c>null</c> when none does.</summary>
    public static string? LineFor(IEnumerable<string> functions)
    {
        var names = functions.ToList();
        if (names.Contains(PreparePayment))
            return $"A supplier is paid only for verified work: the check {WorkChecked} comes before.";
        if (names.Contains(HouseNotice))
            return $"Guests hear that the house is ready only after the check {CleaningCompleted}.";

        return names.Select(PhaseOf).FirstOrDefault(phase => phase is not null) switch
        {
            BuilderPhase.Cleaning => string.Create(
                CultureInfo.InvariantCulture,
                $"The cleaning belongs to the stay that leaves and ends {CleaningCaseRules.ArrivalMargin.TotalMinutes} minutes before the next arrival, often on the same day: start from beforeCheckout or checkoutOccurred."),
            BuilderPhase.Booking when names.Exists(OtherDates.Contains) => "Other dates can be offered only before the arrival: start from beforeCheckin or from the message of the guest.",
            BuilderPhase.Compliance when names.Exists(name => !name.StartsWith("istat.", StringComparison.Ordinal)) => string.Create(
                CultureInfo.InvariantCulture,
                $"Guests are reported to the police from the day of the arrival, within {AlloggiatiTerms.OrdinaryTerm.TotalHours} hours, {AlloggiatiTerms.ShortStayTerm.TotalHours} for the shortest stays."),
            _ => null,
        };
    }

    /// <summary>They asked for something about finished work and said that nobody has to be paid. Who asks for a payment too, only not in every case, is not one of them.</summary>
    public static bool PaysAgainstTheWish(string said, AgentFlowDefinition definition) =>
        definition.Steps.Any(Pays) && WithoutPaying().IsMatch(said) && !Paying().IsMatch(WithoutPaying().Replace(said, string.Empty));

    /// <summary>The ready flow that pays was taken for its checks, and its payment stayed: nobody spoke of money.</summary>
    public static bool PaysWithoutBeingAsked(string said, IReadOnlyList<string> functions, AgentFlowDefinition definition) =>
        definition.Steps.Any(Pays) && NeverSpokeOfPaying(said, functions);

    public static bool NeverSpokeOfPaying(string said, IReadOnlyList<string> functions) =>
        !functions.Contains(PreparePayment) && !OfMoney().IsMatch(OfAnOffer().IsMatch(said) ? Currency().Replace(said, string.Empty) : said);

    /// <summary>
    /// What is said to who put a payment where nobody asked for one. «Accetta tu il prezzo» was written three times as the step that pays: told only to take the payment out, the
    /// model wrote it again. It is told which steps pay and, when no step calls it yet, which function does what was asked.
    /// </summary>
    public static string WhyNotToPay(IReadOnlyList<string> functions, AgentFlowDefinition definition)
    {
        var paying = string.Join(", ", definition.Steps.Where(Pays).Select(step => step.Key));
        var unused = functions.Where(name => name != PreparePayment && !definition.Steps.Any(step => step.Tools.Contains(name))).ToList();
        return unused.Count == 0
            ? $"the person never spoke of paying, and {paying} pays a supplier. Take out every step about the payment: what is left has to do what they asked, with the function that does it"
            : $"the person never spoke of paying, and {paying} pays a supplier. Take it out: what they asked for is done by {string.Join(" or ", unused)}, called in a script step";
    }

    private static bool Pays(AgentFlowStep step) => step.Target == AgentBuiltinKeys.SupplierPayment || step.Tools.Contains(PreparePayment);

    /// <summary>«Se arriva un preventivo fino a 70 euro accettalo»: the price is there only from the moment the supplier sends it.</summary>
    public static bool MissesTheOffer(string said, AgentFlowDefinition definition) => AnOfferArrives().IsMatch(said) && !StartsFromTheOffer(definition);

    // «Sotto i 50 euro accetta il prezzo»: the euros are the price somebody asks, and nobody is paid yet.
    [GeneratedRegex(@"\b(?:preventiv\p{L}*|quot(?:e|es|ation|ations)|offert[ae]|prezz[oi]|prices?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OfAnOffer();

    /// <summary>«Quando finiscono la pulizia controlla le foto»: what starts when the supplier accepts, or when the guest leaves, looks too soon.</summary>
    public static bool MissesTheEnd(string said, AgentFlowDefinition definition) =>
        SpeaksOfTheEnd(said) && definition.Triggers.Any(trigger => trigger.Kind == AgentTriggerKind.Event)
        && !definition.Triggers.Any(trigger => string.Equals(trigger.Event, nameof(RoutineEventType.ActivityCompleted), StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\b(?:quando|appena|dopo che|una volta che|when|once|as soon as|after)\s+(?:[\p{L}']+\s+){0,4}?(?:(?:finisc|finit|complet|termin|conclu)\p{L}*\s+(?:[\p{L}']+\s+){0,2}?(?:pulizi|lavor|intervent)\p{L}*|(?:pulizi|lavor|intervent)\p{L}*\s+(?:è|e'|sono|viene)?\s*(?:finit|complet|termin|conclu)\p{L}*|(?:finish|complet)\p{L}*\s+(?:[\p{L}']+\s+){0,2}?(?:clean|job|work)\p{L}*|(?:clean|job|work)\p{L}*\s+(?:is|are|has been)\s+(?:done|finished|over|completed?))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkIsDone();

    public static bool SpeaksOfTheEnd(string said) => WorkIsDone().IsMatch(said);

    [GeneratedRegex(@"\beuros?\b|€", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Currency();

    [GeneratedRegex(@"\b(?:se|quando|appena|if|when|whenever)\s+(?:\p{L}+\s+){0,4}?(?:arriva|arrivano|ricevo|riceviamo|manda|mandano|invia|inviano|arrives?|comes?|sends?|receive|get)\s+(?:\p{L}+\s+){0,3}?(?:preventiv\p{L}*|quotes?|quotation)\b|\b(?:if|when|whenever)\s+(?:\p{L}+\s+){0,3}?(?:quotes?|quotation)\s+(?:\p{L}+\s+){0,2}?(?:arrives?|comes?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnOfferArrives();

    [GeneratedRegex(@"\b(?:pag\p{L}*|pay\p{L}*|sald\p{L}*|bonific\p{L}*|liquid\p{L}*|compens\p{L}*|fattur\p{L}*|invoic\p{L}*|settl\p{L}*|money|soldi|dev[oi]|dobbiamo|conto|conti|owe|euro|costo)\b|€", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OfMoney();

    [GeneratedRegex($@"\b(?:senza|without)\s+(?:\p{{L}}+\s+){{0,3}}?{PayingWord}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WithoutPaying();

    [GeneratedRegex(PayingWord, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Paying();

    /// <summary>A check put before the step that needs it, where that is the only thing missing.</summary>
    public static (AgentFlowDefinition Definition, IReadOnlyList<string> Codes) WithMissingChecks(AgentFlowDefinition definition, AgentFlowDefinition? before, BuilderAbilities abilities)
    {
        var codes = new List<string>();
        foreach (var step in definition.Steps.Where(step => !BuilderSteps.IsKept(step, before)).ToList())
        {
            var (code, check, name) = IsPaidUnchecked(definition, step) && OnlyPrepares(step) ? (PaidBeforeCheck, WorkChecked, AgentBuilderTexts.Of("StepWorkChecked"))
                : IsReadyUnchecked(definition, step) && step.Tools is [HouseNotice] ? (ReadyBeforeClean, CleaningCompleted, AgentBuilderTexts.Of("StepHouseClean"))
                : (string.Empty, string.Empty, string.Empty);
            if (code.Length == 0 || !abilities.Kinds.Contains(AgentStepKind.Check) || !abilities.Vocabulary.Checks.Contains(check))
                continue;

            definition = BuilderSteps.WithCheckBefore(definition, step.Key, check, name);
            codes.Add(code);
        }

        return (definition, codes);
    }

    public static IEnumerable<BuilderProblem> ProblemsOf(AgentFlowDefinition definition)
    {
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            var path = BuilderSteps.PathOf(i);
            if (IsPaidUnchecked(definition, step))
                yield return new BuilderProblem(PaidBeforeCheck, path, $"the work is not verified yet when this starts. Put a check step with {WorkChecked} before it, or start from activityCompleted");
            if (IsReadyUnchecked(definition, step))
                yield return new BuilderProblem(ReadyBeforeClean, path, $"nothing says that the house is clean yet. Put a check step with {CleaningCompleted} before it");
            if (IsAboutTheNextCleaning(definition, step))
                yield return new BuilderProblem(WrongStay, path, "here the cleaning is the one after the stay that arrives, not the one before it. To have the house clean for the arrival start from beforeCheckout or checkoutOccurred, with the deadline nextArrival");
            if (LooksOnlyAtItsStay(step) && step.Tools.Any(AskForCleaning.Contains) && StartsAlways(definition, IsTooLateToClean))
                yield return new BuilderProblem(StartTooLate, "starts", "guests may arrive on the same day and the cleaning would not be over. Start from beforeCheckout or checkoutOccurred");
            if (LooksOnlyAtItsStay(step) && step.Tools.Any(OtherDates.Contains) && StartsAlways(definition, moment => moment.IsAfterArrival || moment.Anchor == AgentDeadlineAnchors.CheckOut))
                yield return new BuilderProblem(StartTooLate, "starts", "once the guests have arrived CasaZen cannot offer other dates. Start from beforeCheckin");
            if (step.Tools.Contains(AcceptOffer) && step.Kind == AgentStepKind.Script && Asks(definition, step) && !StartsFromTheOffer(definition))
                yield return new BuilderProblem(PriceNotThere, path, "the supplier sends the price hours after the request, and this runs right after it. Write a flow of its own, with relation \"none\", that starts from supplierQuoteReceived");
            if (step.Tools.Contains(AskProof) && LooksOnlyAtItsStay(step) && definition.Triggers.Count > 0 && definition.Triggers.All(start => start.Kind == AgentTriggerKind.Event && start.Event == "activityCompleted"))
                yield return new BuilderProblem(StartTooLate, path, $"once the job is closed CasaZen takes no more photos, and {AskProof} is refused. Read cleaning.proof and show the person what is missing with a confirm step");
            if (step.Kind == AgentStepKind.Check && step.Input.Contains(Proven) && StartsAlways(definition, moment => moment.IsBeforeArrival))
                yield return new BuilderProblem(ReportBeforeArrival, "starts", "guests are reported only from the day of the arrival, so there is no receipt yet. Start from afterCheckin or from a time of the day");
        }

        if (definition.Goal?.Deadline is { } deadline && StartsAlways(definition, moment => IsOver(deadline, moment)))
            yield return new BuilderProblem(StartTooLate, "starts", $"when it starts the deadline before {deadline.Before} is already over. Start earlier");
    }

    public static IEnumerable<BuilderProblem> ProblemsOf(AgentRoutineDraft draft, string path)
    {
        if (MomentOf(AgentVocabulary.NameOf(draft.Routine.Event), ((draft.Routine.Days ?? 0) * 24) + (draft.Routine.Hours ?? 0)) is not { } moment)
            yield break;

        var said = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in draft.Routine.Actions)
        {
            if (action.Type == RoutineActionType.Wait)
                moment = moment with { Hours = moment.Hours + ((action.Days ?? 0) * 24) + (action.Hours ?? 0) };
            var problem = action.Type switch
            {
                RoutineActionType.SendAccessCode or RoutineActionType.MessageToGuest when moment.IsAfterArrival && (action.Type == RoutineActionType.SendAccessCode || LetsIn(action.Message?.Body)) =>
                    new BuilderProblem(MessageAfterArrival, path, "the guests need this to get in and they are already there. Send it before the arrival"),
                RoutineActionType.RequestReview when moment.IsBeforeDeparture => new BuilderProblem(ReviewBeforeDeparture, path, "a review is asked for when the stay is over. Start from checkoutOccurred or afterCheckout"),
                RoutineActionType.CreateCleaningRequest when IsTooLateToClean(moment) =>
                    new BuilderProblem(StartTooLate, path, "guests may arrive on the same day and the cleaning would not be over. Start from beforeCheckout or checkoutOccurred"),
                _ => null,
            };
            if (problem is not null && said.Add(problem.Code))
                yield return problem;
        }
    }

    private static bool Asks(AgentFlowDefinition definition, AgentFlowStep step) => definition.Steps.Any(other => other.Key != step.Key && other.Tools.Any(AskForCleaning.Contains));

    private static bool StartsFromTheOffer(AgentFlowDefinition definition) => definition.Triggers.Any(trigger => string.Equals(trigger.Event, nameof(RoutineEventType.SupplierQuoteReceived), StringComparison.OrdinalIgnoreCase));

    public static BuilderMoment? MomentOf(string? name, int? hours) => name switch
    {
        "beforeCheckin" when hours is { } before => new BuilderMoment(AgentDeadlineAnchors.CheckIn, -before),
        "afterCheckin" when hours is { } after => new BuilderMoment(AgentDeadlineAnchors.CheckIn, after),
        "beforeCheckout" when hours is { } before => new BuilderMoment(AgentDeadlineAnchors.CheckOut, -before),
        "afterCheckout" when hours is { } after => new BuilderMoment(AgentDeadlineAnchors.CheckOut, after),
        "checkinOccurred" => new BuilderMoment(AgentDeadlineAnchors.CheckIn, 0),
        "checkoutOccurred" => new BuilderMoment(AgentDeadlineAnchors.CheckOut, 0),
        _ => null,
    };

    // A flow is wrong about the time only when it is wrong every time it starts.
    private static bool StartsAlways(AgentFlowDefinition definition, Func<BuilderMoment, bool> isSo) =>
        definition.Triggers.Count > 0 && definition.Triggers.All(start => start.Kind == AgentTriggerKind.Event && MomentOf(start.Event, start.OffsetHours) is { } moment && isSo(moment));

    private static bool IsAboutCleaning(string function) => function.StartsWith("cleaning.", StringComparison.Ordinal) || AboutCleaning.Contains(function);

    private static bool LooksOnlyAtItsStay(AgentFlowStep step) => !step.Tools.Any(OtherStays.Contains);

    private static bool IsTooLateToClean(BuilderMoment moment) => moment.Anchor == AgentDeadlineAnchors.CheckOut && moment.Hours > LatestCleaningHours;

    private static bool IsAboutTheNextCleaning(AgentFlowDefinition definition, AgentFlowStep step) =>
        (step.Kind is AgentStepKind.Agent or AgentStepKind.Script ? LooksOnlyAtItsStay(step) && step.Tools.Any(IsAboutCleaning) : step.Kind == AgentStepKind.Check && step.Input.Any(IsAboutCleaning))
        && StartsAlways(definition, moment => moment.IsBeforeArrival);

    // The next arrival is never known here: only the two hours of the stay itself can be compared with its start.
    private static bool IsOver(AgentFlowDeadline deadline, BuilderMoment moment) => deadline.Before switch
    {
        AgentDeadlineAnchors.CheckIn => moment.Anchor == AgentDeadlineAnchors.CheckIn ? moment.Hours * 60 >= -deadline.Minutes : moment.Hours >= 0,
        AgentDeadlineAnchors.CheckOut => moment.Anchor == AgentDeadlineAnchors.CheckOut && moment.Hours * 60 >= -deadline.Minutes,
        _ => false,
    };

    private static bool OnlyPrepares(AgentFlowStep step) => step.Target == AgentBuiltinKeys.SupplierPayment || step.Tools is [PreparePayment];

    private static bool IsPaidUnchecked(AgentFlowDefinition definition, AgentFlowStep step) =>
        (step.Target == AgentBuiltinKeys.SupplierPayment || step.Tools.Contains(PreparePayment)) && LooksOnlyAtItsStay(step)
        && definition.Triggers.Count > 0 && definition.Triggers.All(start => start.Kind == AgentTriggerKind.Event && start.Event != "activityCompleted")
        && !BuilderSteps.IsCheckedBefore(definition, step, WorkChecked, CleaningCompleted, PhotosPresent);

    // A notice that the house will be late goes out exactly because the cleaning is not over.
    private static bool IsReadyUnchecked(AgentFlowDefinition definition, AgentFlowStep step) =>
        step.Tools.Contains(HouseNotice) && LooksOnlyAtItsStay(step) && !step.Tools.Any(name => name.StartsWith("cleaning.", StringComparison.Ordinal))
        && step.When?.Contains("at_risk", StringComparison.Ordinal) != true
        && definition.Triggers.Any(start => start.Kind == AgentTriggerKind.Event) && definition.Triggers.All(start => start.Event != "cleaningOverdue")
        && !BuilderSteps.IsCheckedBefore(definition, step, CleaningCompleted, PhotosPresent, AtRisk);

    private static bool LetsIn(string? body) => body is not null && ToGetIn.Any(variable => body.Contains(variable, StringComparison.Ordinal));
}

/// <summary>How the steps of a definition hold on to each other.</summary>
internal static class BuilderSteps
{
    public static string PathOf(int index) => string.Create(CultureInfo.InvariantCulture, $"steps[{index}]");

    /// <summary>It is as it was in what the plan is written over: the person has it already, or it was tried on many cases.</summary>
    public static bool IsKept(AgentFlowStep step, AgentFlowDefinition? before) => before?.Find(step.Key) is { } old && AgentJson.Serialize(old with { Way = null }) == AgentJson.Serialize(step with { Way = null });

    public static bool IsCheckedBefore(AgentFlowDefinition definition, AgentFlowStep step, params ReadOnlySpan<string> checks)
    {
        var known = checks.ToArray();
        return (step.When is { } when && known.Contains(AgentFlowCondition.Parse(when).Code)) || Before(definition, step).Any(other => other.Kind == AgentStepKind.Check && other.Input.Any(known.Contains));
    }

    public static IReadOnlyList<AgentFlowStep> Before(AgentFlowDefinition definition, AgentFlowStep step)
    {
        var found = new Dictionary<string, AgentFlowStep>(StringComparer.Ordinal);
        var queue = new Queue<string>(step.After);
        while (queue.TryDequeue(out var key))
        {
            if (definition.Find(key) is not { } parent || !found.TryAdd(key, parent))
                continue;
            foreach (var next in parent.After)
                queue.Enqueue(next);
        }

        return [.. found.Values];
    }

    public static AgentFlowDefinition WithCheckBefore(AgentFlowDefinition definition, string key, string check, string name)
    {
        var step = definition.Find(key)!;
        var wanted = check.Replace('.', '-').Replace('_', '-').ToLowerInvariant();
        var free = wanted;
        for (var number = 2; definition.Find(free) is not null; number++)
            free = string.Create(CultureInfo.InvariantCulture, $"{wanted}-{number}");

        var control = new AgentFlowStep { Key = free, Kind = AgentStepKind.Check, After = step.After, When = step.When, Input = [check], Name = new AgentFlowText(name, name) };
        return definition with { Steps = [.. definition.Steps.SelectMany(other => other.Key == key ? [control, step with { After = [free], When = $"step.{free}.ok" }] : new[] { other })] };
    }

    /// <summary>Somebody waits for how this step ends, reads what it says or sends work back to it.</summary>
    public static bool IsLookedAt(AgentFlowDefinition definition, string key) => definition.Steps.Any(step =>
        step.Input.Contains(key) || step.OnReject?.To == key || (step.When is { } when && AgentFlowCondition.Parse(when).StepKey == key));

    public static AgentFlowDefinition Without(AgentFlowDefinition definition, AgentFlowStep gone) => definition with
    {
        Steps = [.. definition.Steps.Where(step => step.Key != gone.Key).Select(step => step.After.Contains(gone.Key) ? step with { After = [.. step.After.Where(key => key != gone.Key).Union(gone.After)] } : step)],
    };
}
