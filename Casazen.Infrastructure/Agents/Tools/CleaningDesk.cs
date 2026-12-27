using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;

namespace Casazen.Infrastructure.Agents.Tools;

public static class CleaningToolCodes
{
    public const string TeamDoesIt = "cleaning.team_does_it";
    public const string OutsideWindow = "cleaning.outside_window";
    public const string NoTimeLeft = "cleaning.no_time_left";
    public const string TakenOver = "cleaning.taken_over";
    public const string AlreadyStarted = "cleaning.already_started";
    public const string ProofAlreadyAsked = "cleaning.proof_already_asked";
    public const string TooEarlyForProof = "cleaning.too_early_for_proof";
    public const string NotReady = "cleaning.not_ready";
    public const string Moved = "cleaning.moved";
    public const string ProofAsked = "cleaning.proof_asked";

    public const string Requested = "supplier.requested";
    public const string PriceAsked = "supplier.price_asked";
    public const string AlreadyRequested = "supplier.already_requested";
    public const string AlreadyRefused = "supplier.already_refused";
    public const string AnotherHasIt = "supplier.another_has_it";
    public const string Reminded = "supplier.reminded";
    public const string Replaced = "supplier.replaced";
    public const string ReplaceAccepted = "supplier.replace_accepted";
    public const string ChargesCard = "supplier.charges_card";
    public const string OfferWaiting = "supplier.offer_waiting";
    public const string NoOffer = "supplier.no_offer";
    public const string OfferChanged = "supplier.offer_changed";
    public const string OfferAccepted = "supplier.offer_accepted";
    public const string OfferDeclined = "supplier.offer_declined";

    public const string NobodyArrives = "guests.nobody_arrives";
    public const string NoChannel = "guests.no_channel";
    public const string Informed = "guests.informed";
    public const string NotInformed = "guests.not_informed";
    public const string AlreadyInformed = "guests.already_informed";
    public const string HouseLate = "guests.house_late";
    public const string NotLate = "guests.house_not_late";
    public const string PersonWillTell = "guests.person_will_tell";
}

/// <param name="LooksBack">The case is read as it was before the departure, on a stay that is over. The agendas of the suppliers are still the ones of today.</param>
public sealed record CleaningDossier(CleaningCase Case, AgentCaseHistory History, DateTime Now, bool LooksBack = false)
{
    public decimal ApprovedAmount => Case.Current is { } request ? History.ApprovedAmount(request.Id) : 0m;

    public DateTime? ProofAskedAt => Case.Current is { } request ? History.LastAt(CleaningAskProofTool.Name, request.Id) : null;

    public bool HasPriceToAgree => Case.Current is { Offer: null } request && CleaningCaseRules.HasOwnPrice(request, ApprovedAmount);

    /// <summary>The guests who enter on the day the others leave: the only ones a cleaning can keep waiting.</summary>
    public Guid? ArrivesSameDay =>
        Case is { NextBookingId: { } next, Window.NextArrivalUtc: { } arrival } && DayOf(arrival) == DayOf(Case.Window.DepartureUtc) ? next : null;

    /// <summary>
    /// Photos that will never come and points of the list that will never be done are for a person to accept: after that yes the job is good as it is. One question asks for both,
    /// the one the flows already know.
    /// </summary>
    public CleaningVerdict Proof => CleaningCaseRules.ProofOf(Case) switch
    {
        { Code: CleaningCaseCodes.PhotosMissing } when IsAcceptedAsItIs => new CleaningVerdict(true, CleaningCaseCodes.PhotosAccepted),
        { Code: CleaningCaseCodes.ListOpen } when IsAcceptedAsItIs => new CleaningVerdict(true, CleaningCaseCodes.ListAccepted),
        var left => left,
    };

    public bool IsReady => CleaningCaseRules.CompletedOf(Case, Now, null).Passed == true && Proof.Passed == true;

    /// <summary>The limit of the flow answers for the prices within it. Above it, or with no limit, only a person does.</summary>
    public bool AllowsPrice(decimal? maxAmount, string? currency) =>
        !HasPriceToAgree
        || (Case.Current is { Price: { } price } request && price <= maxAmount && string.Equals(request.Currency, currency ?? request.Currency, StringComparison.OrdinalIgnoreCase));

    private bool IsAcceptedAsItIs => History.AcceptedByPerson.Contains(CleaningPhotosMissingCheck.Name);

    private DateOnly DayOf(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), RomeCalendar.ZoneOf(Case.TimeZone)));
}

/// <summary>How a cleaning is looked at. A run, and what a person asks now, see it as it is.</summary>
public enum CleaningLook
{
    AsItIs,

    /// <summary>A try of a whole flow on a stay that is over: the day before the departure, with nobody asked yet.</summary>
    BeforeTheDeparture,

    /// <summary>A try that starts from what a supplier did: the job is there, as the supplier left it. One that was paid since is still to pay.</summary>
    AsTheJobWasLeft,
}

/// <summary>What the tools and the controls of a cleaning read together, so that they never judge the same case on different facts.</summary>
public sealed class CleaningDesk(ICleaningCaseReader cases, AgentCaseLog log, TimeProvider clock)
{
    public async Task<CleaningDossier?> OpenAsync(Guid orgId, Guid bookingId, Guid? runId, CleaningLook look, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (await cases.ReadAsync(orgId, bookingId, null, ct) is not { } cleaning)
            return null;
        var looksBack = look == CleaningLook.BeforeTheDeparture && cleaning.Window.DepartureUtc <= now;
        if (looksBack)
        {
            now = cleaning.Window.DepartureUtc.AddDays(-1);
            cleaning = (await cases.ReadAsync(orgId, bookingId, now, ct))!;
        }
        else if (look == CleaningLook.AsTheJobWasLeft && cleaning.Current is { Status: ServiceRequestStatus.Pagato } paid)
        {
            cleaning = cleaning with { Current = paid with { Status = ServiceRequestStatus.Completato } };
        }

        return new CleaningDossier(cleaning, await log.ReadAsync(orgId, bookingId, runId, ct), now, looksBack);
    }

    public Task<CleaningCandidates> CandidatesAsync(Guid orgId, CleaningCase cleaning, CancellationToken ct) => cases.CandidatesAsync(orgId, cleaning, ct);

    public Task<CleaningCandidate?> CandidateAsync(Guid orgId, CleaningCase cleaning, Guid supplierId, DateTime startUtc, bool asSentNow, CancellationToken ct) =>
        cases.CandidateAsync(orgId, cleaning, supplierId, startUtc, asSentNow, ct);

    public static object WindowOf(CleaningDossier dossier)
    {
        ArgumentNullException.ThrowIfNull(dossier);

        var (cleaning, zone) = (dossier.Case, dossier.Case.TimeZone);
        return new
        {
            now = HouseTime.Of(dossier.Now, zone),
            departure = HouseTime.Of(cleaning.Window.DepartureUtc, zone),
            earliestStart = HouseTime.Of(cleaning.Window.EarliestStartUtc, zone),
            latestEnd = HouseTime.Of(cleaning.Window.LatestEndUtc, zone),
            durationMinutes = cleaning.Window.DurationMinutes,
            suggestedStart = HouseTime.Of(cleaning.Window.SuggestedStartUtc, zone),
            nextArrival = HouseTime.Of(cleaning.Window.NextArrivalUtc, zone),
        };
    }

    public static object? RequestOf(CleaningDossier dossier)
    {
        ArgumentNullException.ThrowIfNull(dossier);
        if (dossier.Case.Current is not { } request)
            return null;

        var zone = dossier.Case.TimeZone;
        return new
        {
            serviceRequestId = request.Id,
            supplierId = request.SupplierId,
            state = SupplierRequestStates.Of(request.Status),
            supplierActive = request.SupplierActive,
            start = HouseTime.Of(request.StartUtc, zone),
            end = HouseTime.Of(request.EndUtc, zone),
            fitsWindow = request is not { StartUtc: { } from, EndUtc: { } to } || dossier.Case.Window.Contains(from, to),
            price = request.Price,
            currency = request.Currency,
            priceToAgree = dossier.HasPriceToAgree,
            askedAt = HouseTime.Of(request.AskedAtUtc, zone),
            answerDueAt = HouseTime.Of(request.AnswerDueAtUtc, zone),
            remindedAt = HouseTime.Of(request.RemindedAtUtc, zone),
            canRemind = request is { Status: ServiceRequestStatus.Richiesto, Offer: null } && dossier.Now >= request.RemindableFromUtc,
            offer = request.Offer is not { } offer
                ? null
                : new
                {
                    kind = offer.Kind,
                    amount = offer.Amount,
                    start = HouseTime.Of(offer.StartUtc, zone),
                    end = HouseTime.Of(offer.EndUtc, zone),
                    fitsWindow = Fits(dossier.Case, offer),
                },
        };
    }

    public static bool Fits(CleaningCase cleaning, CleaningOffer offer)
    {
        ArgumentNullException.ThrowIfNull(cleaning);
        ArgumentNullException.ThrowIfNull(offer);
        return offer is not { StartUtc: { } start, EndUtc: { } end } || cleaning.Window.Contains(start, end);
    }

    /// <summary>The words a person reads in a question or in the history. They never go to the AI.</summary>
    public static Dictionary<string, string> Facts(CleaningCase cleaning, string? who, DateTime? whenUtc)
    {
        ArgumentNullException.ThrowIfNull(cleaning);

        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(who))
            facts["who"] = who;
        if (whenUtc is { } moment)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(moment, DateTimeKind.Utc), RomeCalendar.ZoneOf(cleaning.TimeZone));
            facts["day"] = local.ToString("dd/MM", CultureInfo.InvariantCulture);
            facts["time"] = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        return facts;
    }

    public static IReadOnlyList<AgentEvidence> Evidence(CleaningCase cleaning)
    {
        ArgumentNullException.ThrowIfNull(cleaning);
        return [new AgentEvidence("booking", $"/app/short-rent/bookings/{cleaning.BookingId:D}")];
    }
}
