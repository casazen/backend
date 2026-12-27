using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Suppliers;

namespace Casazen.Core.Cleaning.Contracts;

public enum CleaningOfferKind
{
    Price,
    Time,
}

// What the supplier answered instead of a yes: its price, or another time. Whoever accepts it names the moment it was sent, so a newer one is never accepted by mistake.
// Amount: what the host would pay, as the price of a request is.
public sealed record CleaningOffer(CleaningOfferKind Kind, decimal? Amount, DateTime? StartUtc, DateTime? EndUtc, DateTime SentAtUtc);

public sealed record CleaningProof(int PhotosBefore, int PhotosAfter, int RequiredBefore, int RequiredAfter, int ChecklistDone, int ChecklistTotal, bool HasReport)
{
    // Without a to-do list the platform asks for no number of photos: one of the finished work is what the host can look at.
    public int NeededAfter => Math.Max(1, RequiredAfter);

    public int MissingPhotos => Math.Max(0, RequiredBefore - PhotosBefore) + Math.Max(0, NeededAfter - PhotosAfter);

    public static CleaningProof Of(ServiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var photos = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Where(photo => photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.Key)).ToList();
        var checklist = ServiceRequestJson.ReadChecklist(request.ChecklistJson);
        return new CleaningProof(
            photos.Count(photo => photo.Phase == WorkPhotoPhase.Before),
            photos.Count(photo => photo.Phase == WorkPhotoPhase.After),
            ServiceRequestCompletion.RequiredBeforePhotos(request.Category, checklist.Count > 0),
            ServiceRequestCompletion.RequiredAfterPhotos(request.Category, checklist.Count > 0),
            checklist.Count - WorkChecklist.OpenCount(checklist),
            checklist.Count,
            !string.IsNullOrWhiteSpace(request.CompletionNotes));
    }
}

// Price: what the host pays, the one number a person reads, agrees to and limits. With a supplier that charges the card it carries the guarantee of CasaZen (CleaningCaseRules.HostTotal).
// AnswerDueAtUtc: the reminder goes out while the request can still be answered, at half of the time the platform gives, and the rest of it is for the answer to the reminder.
// PriceAgreed: the price is the one the host asked for or accepted. False when the supplier took the job writing its own.
// ChargesCard: a supplier found in the marketplace is paid by CasaZen with the card of the host as soon as it takes the job.
public sealed record CleaningRequestFacts(
    Guid Id,
    Guid SupplierId,
    bool SupplierActive,
    ServiceRequestStatus Status,
    DateTime? StartUtc,
    DateTime? EndUtc,
    decimal? Price,
    string Currency,
    DateTime AskedAtUtc,
    DateTime AnswerDueAtUtc,
    DateTime? RemindedAtUtc,
    DateTime RemindableFromUtc,
    DateTime? StartedAtUtc,
    DateTime? CompletedAtUtc,
    bool HasBackups,
    bool ChargesCard,
    bool PriceAgreed,
    CleaningOffer? Offer,
    CleaningProof Proof);

// The host or a person of its team does this cleaning: nobody has to be asked.
public sealed record CleaningTeamTask(Guid Id, DateTime ScheduledAtUtc, DateTime? CompletedAtUtc);

public sealed record CleaningWindow(DateTime DepartureUtc, DateTime EarliestStartUtc, DateTime LatestEndUtc, DateTime? NextArrivalUtc, int DurationMinutes, DateTime? SuggestedStartUtc)
{
    public bool Contains(DateTime startUtc, DateTime endUtc) => startUtc >= EarliestStartUtc && endUtc <= LatestEndUtc && startUtc < endUtc;
}

public enum CleaningClosing
{
    Refused,
    LeftBySupplier,
    NoAnswer,
    CalledOff,
}

public sealed record CleaningCase(
    Guid BookingId,
    Guid PropertyId,
    bool IsDue,
    string? TimeZone,
    string Currency,
    CleaningWindow Window,
    Guid? NextBookingId,
    CleaningRequestFacts? Current,
    CleaningClosing? LastClosed,
    IReadOnlySet<Guid> RefusedBy,
    IReadOnlySet<Guid> AskedBefore,
    CleaningTeamTask? TeamTask);

// Price and ChargesCard: the terms the request of this supplier would be created with, so the price is what the host would pay.
public sealed record CleaningCandidate(Guid SupplierId, string Name, bool Own, bool Preferred, decimal? Price, bool ChargesCard, bool Free, DateTime? FreeFromUtc, bool Refused, bool AskedBefore);

/// <summary>The first suppliers the screen offers for a cleaning, in its order. <paramref name="LeftOut"/> more follow them: a list that was cut is never read as the whole of them.</summary>
public sealed record CleaningCandidates(IReadOnlyList<CleaningCandidate> Shown, int LeftOut);

/// <summary>A stay that is over, looked at from a moment of its past. For the trials, never for a decision.</summary>
/// <param name="WithRequests">The requests there were at that moment, each as it was then. Without them nobody had been asked yet.</param>
public sealed record CleaningPast(DateTime Moment, bool WithRequests);

public interface ICleaningCaseReader
{
    /// <summary>
    /// The cleaning after one departure as it is now, or as it was at a moment of its <paramref name="past"/>. The house, the stay and who arrives next are always the ones of today.
    /// </summary>
    Task<CleaningCase?> ReadAsync(Guid orgId, Guid bookingId, CleaningPast? past = null, CancellationToken cancellationToken = default);

    Task<CleaningCandidates> CandidatesAsync(Guid orgId, CleaningCase cleaning, CancellationToken cancellationToken = default);

    /// <summary>
    /// One supplier among all those the screen offers, wherever the list is cut: whoever can be asked there can be asked here. With <paramref name="asSentNow"/> its calendar is
    /// read again first, as when a request is created: it is free only if a request sent now would find it free, and a calendar that cannot be read refuses as it would there.
    /// </summary>
    Task<CleaningCandidate?> CandidateAsync(
        Guid orgId, CleaningCase cleaning, Guid supplierId, DateTime? startUtc = null, bool asSentNow = false, CancellationToken cancellationToken = default);
}
