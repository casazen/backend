using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Bookings;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public static class StayToolCodes
{
    public const string BookingNotFound = "booking_not_found";

    public const string Possible = "stays.possible";
    public const string Changeable = "stays.changeable";
    public const string ByPortal = "stays.by_portal";
    public const string ByHost = "stays.by_host";
    public const string Started = "stays.started";
    public const string NotConfirmed = "stays.not_confirmed";
    public const string Cancelled = "stays.cancelled";
    public const string NoChange = "stays.no_change";
    public const string DatesInvalid = "stays.dates_invalid";
    public const string AgesNeeded = "stays.ages_needed";
    public const string TooManyGuests = "stays.too_many_guests";
    public const string Taken = "stays.taken";
    public const string TooLate = "stays.too_late";
    public const string PaymentInProgress = "stays.payment_in_progress";
    public const string RequestPending = "stays.request_pending";
    public const string NoChannel = "stays.no_channel";

    public const string Offered = "stays.offered";
    public const string AlreadyOffered = "stays.already_offered";
    public const string AlreadyDeclined = "stays.already_declined";
    public const string Refund = "stays.refund";
    public const string LowerPrice = "stays.lower_price";
    public const string OutsideRules = "stays.outside_rules";
    public const string SameDayArrival = "stays.same_day_arrival";

    public const string IsPossible = "stays.is_possible";
    public const string Told = "stays.told";
    public const string NothingOffered = "stays.nothing_offered";
    public const string WaitingForGuest = "stays.waiting_for_guest";
    public const string WaitingForHost = "stays.waiting_for_host";
    public const string OfferAccepted = "stays.offer_accepted";
    public const string OfferDeclined = "stays.offer_declined";
    public const string OfferEnded = "stays.offer_ended";
    public const string AlreadyTold = "stays.already_told";
}

/// <param name="AddNights">Nights to add after the last one, or to take off when negative: an AI makes mistakes when it counts the days itself.</param>
public sealed record StayChangeInput(Guid BookingId, DateOnly? Arrival, DateOnly? Departure, int? AddNights, int? Adults, IReadOnlyList<int>? ChildrenAges)
{
    public bool AsksNothing => Arrival is null && Departure is null && AddNights is null && Adults is null && ChildrenAges is null;
}

public sealed record StayTurnover(bool ArrivesSameDay, bool IsNew);

/// <summary>One stay and the other dates somebody asks for it, judged once for the tool that looks, the one that offers and the one that says no.</summary>
/// <param name="Refusal">Why the change cannot be offered, or <c>null</c>. Nothing after the first reason is worked out.</param>
public sealed record StayChangeLook(Booking Booking, StayWish? Wish, string? Refusal)
{
    public IReadOnlyList<StayChangeKind> Kinds { get; init; } = [];

    public BookingEditQuote? Quote { get; init; }

    public decimal? TouristTax { get; init; }

    public DayRuleViolation? Rule { get; init; }

    public StayTurnover? Turnover { get; init; }

    public DateTime? CleaningAtUtc { get; init; }

    public DateTime? OfferUntilUtc { get; init; }

    public GuestStayOffer? Offer { get; init; }

    public GuestStayChange? Pending { get; init; }

    /// <summary>All the guest gets back: what returns online and what the host gives back by hand.</summary>
    public decimal? Refund => Quote is { } quote && (quote.Action == BookingSettlementAction.Refund ? quote.Amount : 0m) + quote.OfflineRefundDue is > 0m and var back ? back : null;

    /// <summary>What the host gives up with the change: the refund, or the part of the price that will not come in.</summary>
    public decimal? MoneyLost => Refund ?? (Quote is { } quote && quote.PreviousTotal - quote.NewTotal is > 0m and var less ? less : null);
}

public sealed class StayChangeDesk(
    AppDbContext db,
    IGuestStayChangeService changes,
    IGuestStayOffers offers,
    IBookingService bookings,
    IPropertyDayRuleService dayRules,
    ICleaningCaseReader cleanings,
    OtaChannelActionPolicy channels,
    TimeProvider clock)
{
    public const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "bookingId": { "type": "string", "format": "uuid" },
            "addNights": { "type": "integer", "minimum": -30, "maximum": 30, "description": "Nights to add after the last one, or to take off when negative. CasaZen works out the new departure. Not together with departure." },
            "arrival": { "type": "string", "format": "date", "description": "The new arrival, when it changes." },
            "departure": { "type": "string", "format": "date", "description": "The new departure, when it changes and addNights is not enough." },
            "adults": { "type": "integer", "minimum": 1, "maximum": 50, "description": "Only when the number changes." },
            "childrenAges": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 17 }, "maxItems": 20, "description": "One age for each child who comes, only when CasaZen asks for them." }
          },
          "required": ["bookingId"],
          "additionalProperties": false
        }
        """;

    public async Task<StayChangeLook?> LookAsync(Guid orgId, StayChangeInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var booking = await db.Bookings.AsNoTracking().Include(b => b.Property).FirstOrDefaultAsync(b => b.Id == input.BookingId && b.OrgId == orgId, ct);
        if (booking is null)
            return null;

        var last = await changes.LatestAsync(orgId, booking.Id, ct);
        var look = new StayChangeLook(booking, null, WhyClosed(booking))
        {
            Offer = await offers.LatestAsync(orgId, booking.Id, ct),
            Pending = last is { ApprovedAt: null, RejectedAt: null } ? last : null,
        };
        if (input.AsksNothing || look.Refusal is not null)
            return look with { Wish = input.AsksNothing ? null : WishOf(booking, input, []) };

        var ages = input.ChildrenAges ?? KnownAges(booking, last);
        if (ages is null)
            return look with { Wish = WishOf(booking, input, []), Refusal = StayToolCodes.AgesNeeded };

        return await JudgeAsync(look with { Wish = WishOf(booking, input, ages) }, input, ct);
    }

    private async Task<StayChangeLook> JudgeAsync(StayChangeLook look, StayChangeInput input, CancellationToken ct)
    {
        var (booking, wish) = (look.Booking, look.Wish!);
        if (input is { AddNights: not null, Departure: not null } || wish.Departure <= wish.Arrival)
            return look with { Refusal = StayToolCodes.DatesInvalid };

        var (adults, children) = BookingGuestCounts.Of(booking);
        if (wish.Arrival == Day(booking.CheckInDate) && wish.Departure == Day(booking.CheckOutDate) && wish.Adults == adults && wish.ChildrenAges.Count == children)
            return look with { Refusal = StayToolCodes.NoChange };

        BookingEditQuote quote;
        decimal tax;
        try
        {
            quote = await changes.QuoteAsync(booking, wish, ct);
            tax = (await bookings.PriceHostStayAsync(
                booking.Property, Utc(wish.Arrival), Utc(wish.Departure), wish.Adults, wish.ChildrenAges.Count, wish.ChildrenAges, booking.TravelsWithPets, ct)).TouristTax.AmountOrZero;
        }
        catch (DomainException refused)
        {
            return look with { Refusal = CodeOf(refused) };
        }

        var until = await offers.EndsAtAsync(booking, wish, ct);
        var kinds = StayChangeRules.KindsOf(new GuestStayChange
        {
            OriginalArrival = booking.CheckInDate,
            OriginalDeparture = booking.CheckOutDate,
            OriginalGuests = adults + children,
            OriginalChildren = children,
            Arrival = Utc(wish.Arrival),
            Departure = Utc(wish.Departure),
            Adults = wish.Adults,
            ChildrenAges = [.. wish.ChildrenAges],
        });
        var cleaning = await cleanings.ReadAsync(booking.OrgId, booking.Id, cancellationToken: ct);
        return look with
        {
            Kinds = kinds,
            Quote = quote,
            TouristTax = tax,
            Rule = await RuleAsync(booking.Property, wish, ct),
            Turnover = await TurnoverAsync(booking, wish, ct),
            CleaningAtUtc = cleaning?.Current?.StartUtc ?? cleaning?.TeamTask?.ScheduledAtUtc,
            OfferUntilUtc = until,
            Refusal = until is null ? StayToolCodes.TooLate : null,
        };
    }

    /// <summary>What the AI reads of a look: dates, amounts and states.</summary>
    public static object Describe(StayChangeLook look)
    {
        ArgumentNullException.ThrowIfNull(look);

        var (booking, zone) = (look.Booking, look.Booking.Property.Timezone);
        var (adults, children) = BookingGuestCounts.Of(booking);
        return new
        {
            bookingId = booking.Id,
            propertyId = booking.PropertyId,
            channel = booking.Source,
            stay = new { arrival = Day(booking.CheckInDate), departure = Day(booking.CheckOutDate), nights = (booking.CheckOutDate.Date - booking.CheckInDate.Date).Days, adults, children },
            canOffer = look.Refusal is null && look.Pending is null,
            why = look.Refusal ?? (look.Pending is null ? null : StayToolCodes.RequestPending),
            asked = look.Wish is not { } wish
                ? null
                : new { arrival = wish.Arrival, departure = wish.Departure, nights = wish.Departure.DayNumber - wish.Arrival.DayNumber, adults = wish.Adults, children = wish.ChildrenAges.Count, kinds = look.Kinds },
            price = look.Quote is not { } quote
                ? null
                : new
                {
                    before = quote.PreviousTotal,
                    after = quote.NewTotal,
                    difference = quote.NewTotal - quote.PreviousTotal,
                    currency = quote.Currency,
                    touristTaxBefore = booking.TouristTax,
                    touristTaxAfter = look.TouristTax,
                    money = quote.Action,
                    moneyTotal = quote.Amount,
                },
            houseRule = look.Rule is not { } rule ? null : new { kind = rule.Kind, date = rule.Date, limit = rule.Limit },
            othersArriveOnDeparture = look.Turnover?.ArrivesSameDay,
            cleaningAt = HouseTime.Of(look.CleaningAtUtc, zone),
            offerUntil = HouseTime.Of(look.OfferUntilUtc, zone),
            lastOffer = look.Offer is not { } offer
                ? null
                : new
                {
                    state = offer.State,
                    arrival = offer.Terms.Arrival,
                    departure = offer.Terms.Departure,
                    total = offer.Terms.NewTotal,
                    currency = offer.Terms.Currency,
                    until = HouseTime.Of(offer.Terms.ExpiresAt, zone),
                },
            guestRequest = look.Pending is not { } pending ? null : new { arrival = Day(pending.Arrival), departure = Day(pending.Departure), total = pending.ProposedTotal, waitsForHost = true },
        };
    }

    /// <summary>The words a person reads in a question. They never go to the AI.</summary>
    public static Dictionary<string, string> Facts(StayChangeLook look)
    {
        ArgumentNullException.ThrowIfNull(look);

        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["house"] = look.Booking.Property.Name };
        if (look.Wish is { } wish)
        {
            facts["from"] = Short(wish.Arrival);
            facts["to"] = Short(wish.Departure);
        }

        if (look.Quote is { } quote)
        {
            facts["before"] = AgentAmounts.Format(quote.PreviousTotal, quote.Currency);
            facts["after"] = AgentAmounts.Format(quote.NewTotal, quote.Currency);
            if (look.Refund is { } refund)
                facts["refund"] = AgentAmounts.Format(refund, quote.Currency);
        }

        if (look.Rule?.Limit is { } limit)
            facts["limit"] = limit.ToString(CultureInfo.InvariantCulture);
        return facts;
    }

    public static IReadOnlyList<AgentEvidence> Evidence(Guid bookingId) => [new AgentEvidence("booking", $"/app/short-rent/bookings/{bookingId:D}")];

    internal static string Short(DateOnly date) => date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    // Only a booking of the host's own site has a guest who can answer an offer in the portal. A portal that lets CasaZen change its bookings, and a booking written by hand, are
    // changed by a person from their page.
    private string? WhyClosed(Booking booking)
    {
        if (booking.Status == BookingStatus.Cancelled)
            return StayToolCodes.Cancelled;
        if (booking.NoShowAt is not null || booking.ArrivedAt is not null || booking.Status is BookingStatus.CheckedIn or BookingStatus.CheckedOut || booking.CheckInDate.Date < clock.TodayInRome())
            return StayToolCodes.Started;
        if (FiscalCopy.IsOtaBookingSource(booking.Source))
            return OtaChannelActionPolicy.IsChannelBooking(booking) && channels.For(booking.Source).CanModify ? StayToolCodes.ByHost : StayToolCodes.ByPortal;
        if (booking.Source != BookingSource.Direct)
            return StayToolCodes.ByHost;
        return changes.IsOpen(booking) ? null : StayToolCodes.NotConfirmed;
    }

    private static string CodeOf(DomainException refused) => refused.Code switch
    {
        BookingErrorCodes.DatesUnavailable => StayToolCodes.Taken,
        BookingErrorCodes.SourceLocked or BookingErrorCodes.OtaBookingChangeNotAllowed => StayToolCodes.ByPortal,
        BookingErrorCodes.InvalidDates or BookingErrorCodes.CheckInInPast or BookingErrorCodes.GuestsInvalid or "guest_stay_change_invalid" => StayToolCodes.DatesInvalid,
        BookingErrorCodes.TooManyGuests => StayToolCodes.TooManyGuests,
        BookingErrorCodes.EditPaymentInProgress => StayToolCodes.PaymentInProgress,
        DirectBookingErrorCodes.ChildAgesRequired or DirectBookingErrorCodes.StayChildAgesRequired => StayToolCodes.AgesNeeded,
        { } code => code,
        null => AgentReasons.ToolError,
    };

    private static StayWish WishOf(Booking booking, StayChangeInput input, IReadOnlyList<int> ages)
    {
        var departure = input.Departure ?? Day(booking.CheckOutDate).AddDays(input.AddNights ?? 0);
        return new StayWish(input.Arrival ?? Day(booking.CheckInDate), departure, input.Adults ?? BookingGuestCounts.Of(booking).Adults, ages);
    }

    // A booking keeps how many children come, not how old they are. The guest who asked for a change before has already written it.
    private static IReadOnlyList<int>? KnownAges(Booking booking, GuestStayChange? last)
    {
        var children = BookingGuestCounts.Of(booking).Children;
        return children == 0 ? [] : last?.ChildrenAges.Length == children ? last.ChildrenAges : null;
    }

    private async Task<DayRuleViolation?> RuleAsync(Property property, StayWish wish, CancellationToken ct)
    {
        var rules = await dayRules.GetRulesForSiteAsync([property.Id], wish.Arrival, wish.Departure.AddDays(1), ct);
        var violation = DayRuleStayChecks.FirstViolation(
            wish.Arrival, wish.Departure, DayRuleRules.TodayOf(property.Timezone, clock.GetUtcNow()), property.MinNights, rules.GetValueOrDefault(property.Id) ?? DayRuleStayChecks.NoRules);

        // How long before one books is a rule for who has not booked yet.
        return violation is { Kind: DayRuleViolationKind.AdvanceTooShort or DayRuleViolationKind.AdvanceTooLong } ? null : violation;
    }

    private async Task<StayTurnover> TurnoverAsync(Booking booking, StayWish wish, CancellationToken ct)
    {
        var after = await ArrivesOnAsync(booking, wish.Departure, ct);
        return new StayTurnover(after, after && !await ArrivesOnAsync(booking, Day(booking.CheckOutDate), ct));
    }

    private async Task<bool> ArrivesOnAsync(Booking booking, DateOnly day, CancellationToken ct)
    {
        var (from, to) = (Utc(day), Utc(day.AddDays(1)));
        return await db.Bookings.AsNoTracking().AnyAsync(
                   b => b.PropertyId == booking.PropertyId && b.Id != booking.Id && b.Status != BookingStatus.Cancelled && b.CheckInDate >= from && b.CheckInDate < to, ct)
               || await db.CalendarBlocks.AsNoTracking().AnyAsync(
                   b => b.PropertyId == booking.PropertyId && b.BookingId == null && b.Source == CalendarBlockSource.ICalImport && b.StartUtc >= from && b.StartUtc < to, ct);
    }

    private static DateOnly Day(DateTime date) => DateOnly.FromDateTime(date);

    private static DateTime Utc(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}
