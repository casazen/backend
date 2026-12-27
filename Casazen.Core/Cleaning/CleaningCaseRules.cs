using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;

namespace Casazen.Core.Cleaning;

public static class CleaningCaseCodes
{
    public const string NotRequested = "cleaning.not_requested";
    public const string WaitingAnswer = "cleaning.waiting_answer";
    public const string NoAnswer = "cleaning.no_answer";
    public const string Refused = "cleaning.refused";
    public const string Cancelled = "cleaning.cancelled";
    public const string OfferWaiting = "cleaning.offer_waiting";
    public const string SupplierGone = "cleaning.supplier_gone";
    public const string TimeChanged = "cleaning.time_changed";
    public const string PriceOverLimit = "cleaning.price_over_limit";
    public const string Accepted = "cleaning.accepted";
    public const string InProgress = "cleaning.in_progress";
    public const string Late = "cleaning.late";
    public const string Completed = "cleaning.completed";
    public const string PhotosMissing = "cleaning.photos_missing";
    public const string PhotosPresent = "cleaning.photos_present";
    public const string PhotosPending = "cleaning.photos_pending";
    public const string PhotosAccepted = "cleaning.photos_accepted";
    public const string ListOpen = "cleaning.list_open";
    public const string ListAccepted = "cleaning.list_accepted";
}

/// <summary>A verdict of one rule on a cleaning: <c>null</c> while it cannot be told yet.</summary>
public readonly record struct CleaningVerdict(bool? Passed, string Code);

public static class CleaningCaseRules
{
    /// <summary>A cleaning is planned to end this long before the guests who follow.</summary>
    public static readonly TimeSpan ArrivalMargin = TimeSpan.FromMinutes(60);

    /// <summary>A job runs a little over without anybody being late.</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(30);

    /// <summary>The last moment to look after a cleaning: one planned until its latest end still has the time it may run over, and the guests can still be told.</summary>
    public static readonly TimeSpan HandOverMargin = ArrivalMargin - LateAfter;

    /// <summary>How long a supplier has to answer when it was asked for the proof of its work.</summary>
    public static readonly TimeSpan ProofAnswerTime = TimeSpan.FromMinutes(60);

    private static readonly TimeSpan JustAfter = TimeSpan.FromMinutes(1);

    public static CleaningWindow Window(DateTime departureUtc, DateTime plannedStartUtc, int durationMinutes, DateTime? nextArrivalUtc, DateTime checkOutDate, string? timeZone, DateTime nowUtc)
    {
        var zone = RomeCalendar.ZoneOf(timeZone);
        var day = DateOnly.FromDateTime(checkOutDate);
        var duration = TimeSpan.FromMinutes(durationMinutes);
        var latest = RomeCalendar.ToUtc(day, CleaningSchedule.LatestEnd, zone);
        // The host may have chosen an evening hour: it stays valid, within the day of the departure.
        if (plannedStartUtc + duration > latest)
            latest = Min(plannedStartUtc + duration, RomeCalendar.ToUtc(day.AddDays(1), TimeOnly.MinValue, zone));
        var guestsWait = nextArrivalUtc - ArrivalMargin < latest;
        if (guestsWait)
            latest = nextArrivalUtc!.Value - ArrivalMargin;

        var earliest = Min(departureUtc, plannedStartUtc);
        // With a little air at the end a job that runs over is still in time: the hour the house is usually cleaned at moves only as far as the departure allows.
        var aim = latest - LateAfter - duration;
        DateTime? suggested = plannedStartUtc;
        if (CleaningSchedule.HasPassed(plannedStartUtc, nowUtc))
        {
            suggested = CleaningSchedule.StartsLeftToday(nowUtc, durationMinutes, latest, timeZone).Select(start => (DateTime?)start).FirstOrDefault();
            if (suggested is { } late && DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(late, zone)) != day)
                suggested = null;
        }
        else if (guestsWait && plannedStartUtc > aim)
        {
            var start = aim > earliest ? aim : earliest;
            suggested = start < nowUtc ? plannedStartUtc : start;
            if (suggested + duration > latest)
                suggested = null;
        }

        return new CleaningWindow(departureUtc, earliest, latest, nextArrivalUtc, durationMinutes, suggested);
    }

    /// <summary><paramref name="priceAllowed"/> is false while a price the supplier wrote by itself waits for the yes of a person.</summary>
    public static CleaningVerdict AcceptedOf(CleaningCase cleaning, DateTime nowUtc, bool priceAllowed)
    {
        ArgumentNullException.ThrowIfNull(cleaning);

        if (cleaning.TeamTask is not null)
            return Yes(CleaningCaseCodes.Accepted);
        if (cleaning.Current is not { } request)
            return No(ClosedCodeOf(cleaning));
        if (IsDone(request.Status))
            return Yes(CleaningCaseCodes.Accepted);
        if (!request.SupplierActive)
            return No(CleaningCaseCodes.SupplierGone);
        if (request.Status == ServiceRequestStatus.Richiesto)
        {
            if (request.Offer is not null)
                return No(CleaningCaseCodes.OfferWaiting);
            if (!IsOnTime(cleaning, request))
                return No(CleaningCaseCodes.TimeChanged);
            return nowUtc >= request.AnswerDueAtUtc ? No(CleaningCaseCodes.NoAnswer) : NotYet(CleaningCaseCodes.WaitingAnswer);
        }

        if (!priceAllowed)
            return No(CleaningCaseCodes.PriceOverLimit);
        return IsOnTime(cleaning, request) ? Yes(CleaningCaseCodes.Accepted) : No(CleaningCaseCodes.TimeChanged);
    }

    public static CleaningVerdict CompletedOf(CleaningCase cleaning, DateTime nowUtc, DateTime? proofAskedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(cleaning);

        if (cleaning.TeamTask is { } task)
            return task.CompletedAtUtc is null ? NotYet(CleaningCaseCodes.InProgress) : Yes(CleaningCaseCodes.Completed);
        if (cleaning.Current is not { } request)
            return No(ClosedCodeOf(cleaning));
        if (IsDone(request.Status))
            return Yes(CleaningCaseCodes.Completed);
        if (!request.SupplierActive)
            return No(CleaningCaseCodes.SupplierGone);
        if (request.Status == ServiceRequestStatus.Richiesto)
            return NotYet(CleaningCaseCodes.WaitingAnswer);
        if (!IsOnTime(cleaning, request))
            return No(CleaningCaseCodes.TimeChanged);

        return IsLate(request, nowUtc) && (proofAskedAtUtc is not { } asked || nowUtc >= asked + ProofAnswerTime)
            ? No(CleaningCaseCodes.Late)
            : NotYet(CleaningCaseCodes.InProgress);
    }

    public static CleaningVerdict PhotosOf(CleaningCase cleaning)
    {
        ArgumentNullException.ThrowIfNull(cleaning);

        if (cleaning.TeamTask is not null)
            return Yes(CleaningCaseCodes.PhotosPresent);
        if (cleaning.Current is not { } request)
            return No(ClosedCodeOf(cleaning));
        if (request.Proof.MissingPhotos == 0)
            return Yes(CleaningCaseCodes.PhotosPresent);
        // The platform takes no more photos of a job that is closed: what is missing now stays missing.
        return IsDone(request.Status) ? No(CleaningCaseCodes.PhotosMissing) : NotYet(CleaningCaseCodes.PhotosPending);
    }

    /// <summary>
    /// What the supplier left of the job: its photos, then its to-do list. The platform closes a job with points of the list not done when a report says why, and nobody ticks
    /// them afterwards: like the photos that are missing, they are for a person to read before the house counts as ready.
    /// </summary>
    public static CleaningVerdict ProofOf(CleaningCase cleaning)
    {
        var photos = PhotosOf(cleaning);
        return photos.Passed == true && cleaning.Current is { } request && IsDone(request.Status) && request.Proof.ChecklistDone < request.Proof.ChecklistTotal
            ? No(CleaningCaseCodes.ListOpen)
            : photos;
    }

    /// <summary>
    /// Somebody was asked, nobody has the job, and the time left is short. Before the first request, and before a supplier that is late was asked for its proof, there is still
    /// something to do without a person.
    /// </summary>
    public static bool IsAtRisk(CleaningCase cleaning, DateTime nowUtc, DateTime deadlineUtc, TimeSpan notice, DateTime? proofAskedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(cleaning);

        if (cleaning.TeamTask is not null || nowUtc < deadlineUtc - notice || (cleaning.Current is null && cleaning.LastClosed is null))
            return false;
        return cleaning.Current is not { } request || request.Status == ServiceRequestStatus.Richiesto || (!IsDone(request.Status) && !request.SupplierActive)
            || (proofAskedAtUtc is not null && CompletedOf(cleaning, nowUtc, proofAskedAtUtc).Code == CleaningCaseCodes.Late);
    }

    /// <summary>When the verdicts of a cleaning change with nobody doing anything: the answer that was due, the job that should be over.</summary>
    public static DateTime? ChangesAt(CleaningCase cleaning, DateTime nowUtc, DateTime? proofAskedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(cleaning);

        if (cleaning.TeamTask is not null || cleaning.Current is not { } request || IsDone(request.Status))
            return null;
        if (request.Status == ServiceRequestStatus.Richiesto)
            return request.AnswerDueAtUtc > nowUtc ? request.AnswerDueAtUtc : null;

        var late = proofAskedAtUtc + ProofAnswerTime ?? request.EndUtc + LateAfter + JustAfter;
        return late > nowUtc ? late : null;
    }

    public static bool IsDone(ServiceRequestStatus status) => status is ServiceRequestStatus.Completato or ServiceRequestStatus.Pagato;

    public static bool IsLate(CleaningRequestFacts request, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.EndUtc is { } end && nowUtc > end + LateAfter;
    }

    /// <summary>A supplier may take the job writing its own price: nobody has agreed to it yet, unless somebody already said yes to as much.</summary>
    public static bool HasOwnPrice(CleaningRequestFacts request, decimal approvedAmount)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request is { Status: not ServiceRequestStatus.Richiesto, PriceAgreed: false, Price: { } price } && price > approvedAmount;
    }

    /// <summary>
    /// What the host pays for a price of the supplier. One found in the marketplace costs the guarantee of CasaZen on top: every price of a cleaning is this total, so that what a
    /// person reads, what they said yes to and the limit of a flow are the same money.
    /// </summary>
    public static decimal? HostTotal(int? supplierPriceCents, decimal surchargePercent) =>
        supplierPriceCents is { } cents ? (cents + SupplierCommission.SurchargeCents(cents, surchargePercent)) / 100m : null;

    private static bool IsOnTime(CleaningCase cleaning, CleaningRequestFacts request) =>
        request.StartedAtUtc is not null || request is not { StartUtc: { } start, EndUtc: { } end } || cleaning.Window.Contains(start, end);

    private static string ClosedCodeOf(CleaningCase cleaning) => cleaning.LastClosed switch
    {
        CleaningClosing.Refused => CleaningCaseCodes.Refused,
        CleaningClosing.NoAnswer => CleaningCaseCodes.NoAnswer,
        CleaningClosing.LeftBySupplier or CleaningClosing.CalledOff => CleaningCaseCodes.Cancelled,
        _ => CleaningCaseCodes.NotRequested,
    };

    private static DateTime Min(DateTime one, DateTime other) => one < other ? one : other;

    private static CleaningVerdict Yes(string code) => new(true, code);

    private static CleaningVerdict No(string code) => new(false, code);

    private static CleaningVerdict NotYet(string code) => new(null, code);
}
