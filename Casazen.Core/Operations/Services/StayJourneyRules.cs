namespace Casazen.Core.Operations.Services;

public enum StayStepState
{
    Done,
    YourTurn,
    GuestTurn,
    InProgress,
    Waiting,
    Blocked,
    Scheduled,
    NotRequired,
}

public enum StayActor
{
    Host,
    Guest,
    System,
    Supplier,
}

public enum StayCheckInFact
{
    NotSent,
    Sent,
    InProgress,
    Completed,
    Expired,
}

public enum StayIdentityFact
{
    NotStarted,
    AwaitingOperator,
    AwaitingPhoto,
    Approved,
    Rejected,
}

public enum StayAlloggiatiFact
{
    NotDue,
    Scheduled,
    ToSend,
    Sent,
    Failed,
}

public enum StayCleaningFact
{
    None,
    Unassigned,
    Requested,
    Assigned,
    Done,
}

public static class StayStepKeys
{
    public const string Payment = "payment";
    public const string CheckIn = "checkin";
    public const string Identity = "identity";
    public const string Alloggiati = "alloggiati";
    public const string AccessCode = "accessCode";
    public const string Arrival = "arrival";
    public const string Cleaning = "cleaning";
    public const string Departure = "departure";

    public static IReadOnlyList<string> Ordered { get; } = [Payment, CheckIn, Identity, Alloggiati, AccessCode, Arrival, Cleaning, Departure];

    public static IReadOnlySet<string> Required { get; } = new HashSet<string>(StringComparer.Ordinal) { CheckIn, Identity, Alloggiati, Arrival, Departure };

    public static string? ModuleOf(string key) => key switch
    {
        Identity or AccessCode => "identification",
        Cleaning => "operations",
        _ => null,
    };
}

public static class StayJourneyErrors
{
    public const string StepRequired = "stay_journey_step_required";
    public const string StepRequiredMessageKey = "StayJourneyStepRequired";
    public const string ThresholdInvalid = "stay_journey_threshold_invalid";
    public const string ThresholdInvalidMessageKey = "StayJourneyThresholdInvalid";
    public const string StepUnknown = "stay_journey_step_unknown";
    public const string StepUnknownMessageKey = "StayJourneyStepUnknown";
}

public sealed record StayJourneyFacts(
    Guid BookingId,
    DateTime ArrivalAtUtc,
    DateTime DepartureAtUtc,
    bool InSwitzerland,
    decimal AmountDue,
    decimal Collected,
    bool CollectedByChannel,
    string Currency,
    StayCheckInFact CheckIn,
    int GuestsExpected,
    int GuestsCompleted,
    bool IdentityRequired,
    StayIdentityFact Identity,
    StayAlloggiatiFact Alloggiati,
    bool AccessCodeConfigured,
    bool AccessCodeReleased,
    bool Arrived,
    bool Departed,
    bool CleaningAvailable,
    StayCleaningFact Cleaning,
    string? ExpectedArrivalTime,
    bool CleaningByRoutine = false,
    bool CheckInLinkScheduled = false,
    bool IdentityAvailable = false);

public sealed record StayJourneyPolicy(int BlockedThresholdHours, IReadOnlySet<string> DisabledSteps)
{
    public const int DefaultThresholdHours = 48;

    public static IReadOnlyList<int> AllowedThresholds { get; } = [24, 48, 72];

    public static StayJourneyPolicy Default { get; } = new(DefaultThresholdHours, new HashSet<string>(StringComparer.Ordinal));
}

public sealed record StayStepText(string Code, IReadOnlyList<object> Args);

public sealed record StayStep(string Key, StayStepState State, StayActor? Actor, DateTime? DueAt, StayStepText Text, string? Task);

public sealed record StayNextAction(string Step, StayActor Actor, DateTime? DueAt, StayStepText Text);

public sealed record StayJourney(
    Guid BookingId,
    bool ArrivalBlocked,
    string? BlockedReason,
    int BlockedThresholdHours,
    StayNextAction? NextAction,
    int PendingDecisions,
    IReadOnlyList<StayStep> Steps,
    bool InSwitzerland = false)
{
    public StayStep? Step(string key) => Steps.FirstOrDefault(s => s.Key == key);
}

// Pure: the same facts give the same journey for the booking page, the tasks, the check-in queue and the planner, so they never disagree.
public static class StayJourneyRules
{
    public static StayJourney Compute(StayJourneyFacts facts, StayJourneyPolicy policy, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(policy);
        var blockFrom = facts.ArrivalAtUtc.AddHours(-policy.BlockedThresholdHours);
        var inBlockWindow = nowUtc >= blockFrom && !facts.Arrived && !facts.Departed;

        var steps = new List<StayStep>();
        void Add(StayStep? step)
        {
            if (step is not null && step.State != StayStepState.NotRequired && !policy.DisabledSteps.Contains(step.Key))
                steps.Add(step);
        }

        Add(Payment(facts));
        var checkIn = CheckIn(facts, blockFrom, inBlockWindow);
        Add(checkIn);
        var identity = facts.IdentityRequired ? Identity(facts, checkIn.State == StayStepState.Done, inBlockWindow) : null;
        // A visible manual check must not introduce a new arrival or access-code requirement.
        Add(identity ?? (facts.IdentityAvailable ? Identity(facts, checkIn.State == StayStepState.Done, false) : null));
        Add(Alloggiati(facts));
        Add(AccessCode(facts, identity));
        Add(Arrival(facts));
        Add(Cleaning(facts));
        Add(Departure(facts));

        var blockedReason = !inBlockWindow ? null
            : checkIn.State != StayStepState.Done ? StayStepKeys.CheckIn
            : identity is not null && identity.State != StayStepState.Done ? StayStepKeys.Identity
            : null;

        var hostSteps = steps.Where(s => s.Actor == StayActor.Host && s.State is StayStepState.YourTurn or StayStepState.Blocked).ToList();
        var next = hostSteps.FirstOrDefault()
            ?? steps.FirstOrDefault(s => s.State is StayStepState.GuestTurn or StayStepState.Blocked);
        return new StayJourney(
            facts.BookingId,
            blockedReason is not null,
            blockedReason,
            policy.BlockedThresholdHours,
            next is { Actor: { } actor } ? new StayNextAction(next.Key, actor, next.DueAt, next.Text) : null,
            hostSteps.Count,
            steps,
            facts.InSwitzerland);
    }

    private static StayStep? Payment(StayJourneyFacts f)
    {
        if (f.CollectedByChannel)
            return new(StayStepKeys.Payment, StayStepState.Done, StayActor.System, null, Text("payment_by_channel"), null);
        if (f.AmountDue <= 0m)
            return null;
        if (f.Collected >= f.AmountDue)
            return new(StayStepKeys.Payment, StayStepState.Done, null, null, Text("payment_paid"), null);
        return new(StayStepKeys.Payment, StayStepState.YourTurn, StayActor.Host, f.ArrivalAtUtc,
            Text("payment_balance_due", f.AmountDue - f.Collected, f.Currency), StayStepKeys.Payment);
    }

    private static StayStep CheckIn(StayJourneyFacts f, DateTime blockFrom, bool inBlockWindow)
    {
        if (f.CheckIn == StayCheckInFact.Completed || f.Arrived || f.Departed)
            return new(StayStepKeys.CheckIn, StayStepState.Done, null, null, Text("checkin_done", f.GuestsCompleted, f.GuestsExpected), null);

        // The link the system sends on its own is not the host's job until its day has come and it has not gone.
        if (f.CheckIn == StayCheckInFact.NotSent && f.CheckInLinkScheduled && !inBlockWindow)
            return new(StayStepKeys.CheckIn, StayStepState.Scheduled, StayActor.System, blockFrom, Text("checkin_link_scheduled"), null);

        var (state, actor, text) = f.CheckIn switch
        {
            StayCheckInFact.NotSent => (StayStepState.YourTurn, StayActor.Host, Text("checkin_not_sent")),
            StayCheckInFact.Expired => (StayStepState.YourTurn, StayActor.Host, Text("checkin_expired")),
            _ => (StayStepState.GuestTurn, StayActor.Guest, Text("checkin_progress", f.GuestsCompleted, f.GuestsExpected)),
        };
        return new(StayStepKeys.CheckIn, inBlockWindow ? StayStepState.Blocked : state, actor, blockFrom, text, StayStepKeys.CheckIn);
    }

    private static StayStep Identity(StayJourneyFacts f, bool checkInDone, bool inBlockWindow)
    {
        if (f.Identity == StayIdentityFact.Approved)
            return new(StayStepKeys.Identity, StayStepState.Done, null, null, Text("identity_approved"), null);

        var (state, actor, text, task) = f.Identity switch
        {
            StayIdentityFact.AwaitingOperator => (StayStepState.YourTurn, StayActor.Host, Text("identity_to_verify"), StayStepKeys.Identity),
            StayIdentityFact.Rejected => (StayStepState.YourTurn, StayActor.Host, Text("identity_rejected"), StayStepKeys.Identity),
            StayIdentityFact.AwaitingPhoto => (StayStepState.GuestTurn, StayActor.Guest, Text("identity_photo_requested"), (string?)null),
            _ when !f.IdentityRequired => (StayStepState.Waiting, (StayActor?)null, Text("identity_not_started"), (string?)null),
            _ when !checkInDone => (StayStepState.Waiting, StayActor.Guest, Text("identity_waiting_checkin"), (string?)null),
            _ => (StayStepState.GuestTurn, StayActor.Guest, Text("identity_not_started"), (string?)null),
        };
        if (inBlockWindow)
            state = StayStepState.Blocked;
        return new(StayStepKeys.Identity, state, actor, f.ArrivalAtUtc, text, task);
    }

    private static StayStep? Alloggiati(StayJourneyFacts f)
    {
        var prefix = f.InSwitzerland ? "canton" : "alloggiati";
        return f.Alloggiati switch
        {
            StayAlloggiatiFact.NotDue => null,
            StayAlloggiatiFact.Sent => new(StayStepKeys.Alloggiati, StayStepState.Done, null, null, Text($"{prefix}_sent"), null),
            StayAlloggiatiFact.Failed => new(StayStepKeys.Alloggiati, StayStepState.YourTurn, StayActor.Host, f.ArrivalAtUtc.Date.AddDays(1),
                Text($"{prefix}_failed"), StayStepKeys.Alloggiati),
            StayAlloggiatiFact.ToSend => new(StayStepKeys.Alloggiati, StayStepState.YourTurn, StayActor.Host, f.ArrivalAtUtc.Date.AddDays(1),
                Text($"{prefix}_to_send"), StayStepKeys.Alloggiati),
            _ => new(StayStepKeys.Alloggiati, StayStepState.Scheduled, StayActor.System, f.ArrivalAtUtc, Text($"{prefix}_scheduled"), null),
        };
    }

    private static StayStep? AccessCode(StayJourneyFacts f, StayStep? identity)
    {
        if (!f.AccessCodeConfigured)
            return null;
        if (f.AccessCodeReleased)
            return new(StayStepKeys.AccessCode, StayStepState.Done, null, null, Text("access_code_sent"), null);
        if (identity is not null && identity.State != StayStepState.Done)
            return new(StayStepKeys.AccessCode, StayStepState.Waiting, StayActor.System, f.ArrivalAtUtc, Text("access_code_waiting_identity"), null);
        if (f.Arrived)
            return new(StayStepKeys.AccessCode, StayStepState.YourTurn, StayActor.Host, f.ArrivalAtUtc, Text("access_code_to_send"), StayStepKeys.AccessCode);
        return new(StayStepKeys.AccessCode, StayStepState.Scheduled, StayActor.System, f.ArrivalAtUtc, Text("access_code_scheduled"), null);
    }

    private static StayStep Arrival(StayJourneyFacts f) => f.Arrived || f.Departed
        ? new(StayStepKeys.Arrival, StayStepState.Done, null, null, Text("arrival_done"), null)
        : new(StayStepKeys.Arrival, StayStepState.Scheduled, StayActor.Guest, f.ArrivalAtUtc,
            string.IsNullOrWhiteSpace(f.ExpectedArrivalTime) ? Text("arrival_scheduled") : Text("arrival_expected_at", f.ExpectedArrivalTime!), null);

    private static StayStep? Cleaning(StayJourneyFacts f)
    {
        if (!f.CleaningAvailable)
            return null;
        return f.Cleaning switch
        {
            StayCleaningFact.Done => new(StayStepKeys.Cleaning, StayStepState.Done, null, null, Text("cleaning_done"), null),
            StayCleaningFact.Assigned => new(StayStepKeys.Cleaning, StayStepState.InProgress, StayActor.Supplier, f.DepartureAtUtc, Text("cleaning_assigned"), null),
            StayCleaningFact.Requested => new(StayStepKeys.Cleaning, StayStepState.InProgress, StayActor.Supplier, f.DepartureAtUtc, Text("cleaning_requested"), null),
            StayCleaningFact.Unassigned when !f.CleaningByRoutine => new(StayStepKeys.Cleaning, StayStepState.YourTurn, StayActor.Host, f.DepartureAtUtc, Text("cleaning_unassigned"),
                StayStepKeys.Cleaning),
            _ when f.CleaningByRoutine => new(StayStepKeys.Cleaning, StayStepState.Scheduled, StayActor.System, f.DepartureAtUtc, Text("cleaning_routine"), null),
            _ => new(StayStepKeys.Cleaning, StayStepState.YourTurn, StayActor.Host, f.DepartureAtUtc, Text("cleaning_to_schedule"), StayStepKeys.Cleaning),
        };
    }

    private static StayStep Departure(StayJourneyFacts f) => f.Departed
        ? new(StayStepKeys.Departure, StayStepState.Done, null, null, Text("departure_done"), null)
        : new(StayStepKeys.Departure, StayStepState.Scheduled, StayActor.Guest, f.DepartureAtUtc, Text("departure_scheduled"), null);

    private static StayStepText Text(string code, params object[] args) => new(code, args);
}
