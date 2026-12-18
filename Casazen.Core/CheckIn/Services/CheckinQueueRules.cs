using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Casazen.Core.Services;

namespace Casazen.Core.CheckIn.Services;

public enum CheckinQueueFilter
{
    ToVerify,
    AwaitingGuest,
    Ready,
    Closed,
}

public enum CheckinCaseKind
{
    Verification,
    ManualApproval,
    PhotoRequested,
}

public static class CheckinCaseReasons
{
    public const string FaceMatchBelowThreshold = "face_match_below_threshold";
    public const string DocumentUnreadable = "document_unreadable";
    public const string DocumentExpired = "document_expired";
    public const string LivenessFailed = "liveness_failed";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [FaceMatchBelowThreshold, DocumentUnreadable, DocumentExpired, LivenessFailed, Other];

    private static readonly HashSet<string> LivenessChecks = new(StringComparer.Ordinal)
    {
        VerificationReasons.Checks.Liveness,
        VerificationReasons.Checks.ActivePose,
        VerificationReasons.Checks.PresenceChallenge,
        VerificationReasons.Checks.PresenceTiming,
        VerificationReasons.Checks.PresenceContinuity,
        VerificationReasons.Checks.PresenceSingleFace,
        VerificationReasons.Checks.PresenceQuality,
    };

    private static readonly HashSet<string> DocumentReadChecks = new(StringComparer.Ordinal)
    {
        VerificationReasons.Checks.Quality,
        VerificationReasons.Checks.DocumentLayout,
        VerificationReasons.Checks.DocumentSide,
        VerificationReasons.Checks.MrzConsistency,
        VerificationReasons.Checks.DocumentFormat,
    };

    // The first check that did not pass names the case: the operator reads why the automatic decision stopped, in the order the checks ran.
    public static string? Of(IReadOnlyList<VerificationReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        var failed = reasons.FirstOrDefault(r => r.Result is not (VerificationReasons.Results.Passed or VerificationReasons.Results.NotRun
            or VerificationReasons.Results.NotApplicable));
        if (failed is null)
            return null;
        if (failed.Result == VerificationReasons.Results.Expired)
            return DocumentExpired;
        if (failed.Check == VerificationReasons.Checks.Similarity)
            return FaceMatchBelowThreshold;
        if (LivenessChecks.Contains(failed.Check))
            return LivenessFailed;
        if (failed.Result == VerificationReasons.Results.Unreadable || DocumentReadChecks.Contains(failed.Check))
            return DocumentUnreadable;
        return Other;
    }
}

public sealed record CheckinCase(CheckinCaseKind Kind, string? ReasonCode);

public sealed record CheckinQueueItem(StayBookingHeader Booking, StayJourney Journey, CheckinQueueFilter Filter, DateTime? DecideBy, CheckinCase? Case);

public sealed record CheckinQueueCounts(int ToVerify, int AwaitingGuest, int Ready, int Closed);

public sealed record CheckinQueuePage(CheckinQueueCounts Counts, IReadOnlyList<CheckinQueueItem> Items, int Page, int PageSize, int TotalCount);

public static class CheckinQueueRules
{
    public const int DefaultDays = 14;
    public const int MaxDays = 62;
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    public static IReadOnlyList<string> QueueSteps { get; } = [StayStepKeys.CheckIn, StayStepKeys.Identity, StayStepKeys.Alloggiati, StayStepKeys.AccessCode];

    // One bucket per booking, so the counts of the tabs add up: a closed stay is closed whatever its steps say, a decision of the host comes before
    // what the guest still has to do.
    public static CheckinQueueFilter FilterOf(StayJourneyEntry entry, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var journey = entry.Journey;
        if (entry.Booking.Cancelled || IsDone(journey, StayStepKeys.Arrival) || IsDone(journey, StayStepKeys.Departure) || entry.Booking.Departure < today)
            return CheckinQueueFilter.Closed;
        if (journey.Step(StayStepKeys.Identity) is { Task: StayStepKeys.Identity, Actor: StayActor.Host })
            return CheckinQueueFilter.ToVerify;
        var checkIn = journey.Step(StayStepKeys.CheckIn);
        var identity = journey.Step(StayStepKeys.Identity);
        if ((checkIn is not null && checkIn.State != StayStepState.Done) || (identity is not null && identity.State != StayStepState.Done))
            return CheckinQueueFilter.AwaitingGuest;
        return CheckinQueueFilter.Ready;
    }

    public static IReadOnlyList<StayStep> StepsOf(StayJourney journey)
    {
        ArgumentNullException.ThrowIfNull(journey);
        return [.. journey.Steps.Where(s => QueueSteps.Contains(s.Key, StringComparer.Ordinal))];
    }

    public static DateTime? DecideByOf(StayJourney journey, CheckinQueueFilter filter) =>
        filter == CheckinQueueFilter.ToVerify ? journey.Step(StayStepKeys.Identity)?.DueAt : null;

    public static CheckinQueuePage Page(
        IReadOnlyList<CheckinQueueItem> all, CheckinQueueFilter filter, int page, int pageSize)
    {
        ArgumentNullException.ThrowIfNull(all);
        var counts = new CheckinQueueCounts(
            all.Count(i => i.Filter == CheckinQueueFilter.ToVerify),
            all.Count(i => i.Filter == CheckinQueueFilter.AwaitingGuest),
            all.Count(i => i.Filter == CheckinQueueFilter.Ready),
            all.Count(i => i.Filter == CheckinQueueFilter.Closed));
        var selected = all.Where(i => i.Filter == filter);
        selected = filter == CheckinQueueFilter.Closed
            ? selected.OrderByDescending(i => i.Booking.ArrivalAtUtc).ThenBy(i => i.Booking.BookingCode, StringComparer.Ordinal)
            : selected.OrderBy(i => i.DecideBy ?? i.Booking.ArrivalAtUtc).ThenBy(i => i.Booking.ArrivalAtUtc).ThenBy(i => i.Booking.BookingCode, StringComparer.Ordinal);
        var list = selected.ToList();
        return new CheckinQueuePage(counts, [.. list.Skip((page - 1) * pageSize).Take(pageSize)], page, pageSize, list.Count);
    }

    private static bool IsDone(StayJourney journey, string key) => journey.Step(key) is { State: StayStepState.Done };
}

public static class CheckinQueueErrors
{
    public const string PeriodInvalid = "checkin_queue_period_invalid";
    public const string PeriodInvalidMessageKey = "CheckinQueuePeriodInvalid";
    public const string PageInvalid = "checkin_queue_page_invalid";
    public const string PageInvalidMessageKey = "CheckinQueuePageInvalid";
}
