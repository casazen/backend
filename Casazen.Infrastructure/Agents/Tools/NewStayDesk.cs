using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public static class NewStayCodes
{
    public const string DataMissing = "booking.data_missing";
    public const string Quoted = "booking.quoted";
    public const string HousesFree = "booking.houses_free";
    public const string DatesTaken = "booking.dates_taken";
    public const string DatesInvalid = "booking.dates_invalid";
    public const string TooManyGuests = "booking.too_many_guests";
    public const string PriceChanged = "booking.price_changed";
    public const string PortalSendsIt = "booking.portal_sends_it";
    public const string GuestNotFound = "booking.guest_not_found";
    public const string EmailInvalid = "booking.email_invalid";
    public const string BelowMinimum = "booking.below_minimum";
    public const string Created = "booking.created";
    public const string AlreadyCreated = "booking.already_created";
    public const string NothingCreated = "booking.nothing_created";
}

/// <summary>The questions a new booking needs answered, in the order a person is asked them.</summary>
public static class NewStayFields
{
    public const string House = "house";
    public const string CheckIn = "checkIn";
    public const string CheckOut = "checkOut";
    public const string Guests = "guests";
    public const string ChildrenAges = "childrenAges";
    public const string Channel = "channel";
    public const string Price = "price";
    public const string GuestName = "guestName";
    public const string Email = "email";
}

public sealed record StayDraft(Guid? PropertyId, DateOnly? CheckIn, DateOnly? CheckOut, int? Nights, int? Adults, int? Children, IReadOnlyList<int>? ChildrenAges)
{
    public DateOnly? Departure => CheckOut ?? (Nights is { } nights ? CheckIn?.AddDays(nights) : null);

    public int ChildrenCount => Children ?? ChildrenAges?.Count ?? 0;

    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        if (PropertyId is null)
            missing.Add(NewStayFields.House);
        if (CheckIn is null)
            missing.Add(NewStayFields.CheckIn);
        if (Departure is null)
            missing.Add(NewStayFields.CheckOut);
        if (Adults is null)
            missing.Add(NewStayFields.Guests);
        if (ChildrenCount > 0 && ChildrenAges?.Count != ChildrenCount)
            missing.Add(NewStayFields.ChildrenAges);
        return missing;
    }
}

/// <param name="Refusal">Why the stay cannot be booked at this price, or <c>null</c>.</param>
/// <param name="PortalBlockId">The nights are taken by a calendar of a portal with exactly these dates: the booking may complete it.</param>
public sealed record StayQuote(Property Property, DateOnly CheckIn, DateOnly CheckOut, DirectBookingQuote? Price, string? Refusal, bool IsFree, Guid? PortalBlockId)
{
    public int Nights => CheckOut.DayNumber - CheckIn.DayNumber;

    public bool IsBelowMinimum => Property.MinNights is { } minimum && Nights < minimum;
}

/// <summary>What a new stay costs and whether its nights are free, for the tool that answers and for the one that writes the booking. Nothing is held and nothing is changed.</summary>
public sealed class NewStayDesk(AppDbContext db, IBookingService bookings, IBookingRepository bookingRecords, IHostCalendarService calendar, TimeProvider clock)
{
    private const int AroundDays = 21;
    private const int MostHouses = 10;
    private const int MostPeriods = 5;

    public async Task<Property?> HouseAsync(HouseScope houses, Guid propertyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(houses);
        return houses.Contains(propertyId)
            ? await db.Properties.AsNoTracking().Where(property => property.OrgId == houses.Host.OrgId && property.Id == propertyId).InScope(houses.Host).FirstOrDefaultAsync(ct)
            : null;
    }

    public async Task<StayQuote> QuoteAsync(Property property, StayDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(draft);

        var (checkIn, checkOut) = (draft.CheckIn!.Value, draft.Departure!.Value);
        if (checkOut <= checkIn || checkIn < clock.TodayInRomeAsDateOnly())
            return new StayQuote(property, checkIn, checkOut, null, NewStayCodes.DatesInvalid, false, null);

        DirectBookingQuote price;
        try
        {
            price = await bookings.PriceHostStayAsync(property, Utc(checkIn), Utc(checkOut), draft.Adults!.Value, draft.ChildrenCount, draft.ChildrenAges ?? [], cancellationToken: ct);
        }
        catch (DomainException refused)
        {
            return new StayQuote(property, checkIn, checkOut, null, CodeOf(refused), false, null);
        }

        var free = await IsFreeAsync(property.Id, checkIn, checkOut, ct);
        return new StayQuote(property, checkIn, checkOut, price, free ? null : NewStayCodes.DatesTaken, free, free ? null : await PortalBlockAsync(property.Id, checkIn, checkOut, ct));
    }

    /// <summary>The houses with those nights free and room for everybody, the cheapest first.</summary>
    public async Task<IReadOnlyList<StayQuote>> FreeHousesAsync(HouseScope houses, StayDraft draft, Guid? except, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(houses);
        ArgumentNullException.ThrowIfNull(draft);

        var (checkIn, checkOut) = (draft.CheckIn!.Value, draft.Departure!.Value);
        if (checkOut <= checkIn)
            return [];

        var guests = draft.Adults!.Value + draft.ChildrenCount;
        var candidates = await db.Properties.AsNoTracking()
            .Where(property => property.OrgId == houses.Host.OrgId && property.IsActive && !property.IsPaused && property.ArchivedAt == null
                               && property.RentalMode == RentalMode.Short && property.MaxGuests >= guests && property.Id != except)
            .InScope(houses.Host)
            .OrderBy(property => property.MaxGuests).ThenBy(property => property.Id)
            .ToListAsync(ct);
        var free = new List<StayQuote>();
        foreach (var property in candidates.Where(property => houses.Contains(property.Id)))
        {
            if (free.Count == MostHouses)
                break;
            if (await QuoteAsync(property, draft with { PropertyId = property.Id }, ct) is { IsFree: true, Price: not null } quote)
                free.Add(quote);
        }

        return [.. free.OrderBy(quote => quote.Price!.TotalPrice)];
    }

    /// <summary>The free periods of the house around those dates that are long enough, as the calendar shows them.</summary>
    public async Task<IReadOnlyList<(DateOnly From, DateOnly To)>> NearAsync(HouseScope houses, StayQuote quote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(houses);
        ArgumentNullException.ThrowIfNull(quote);

        var today = clock.TodayInRomeAsDateOnly();
        var from = quote.CheckIn.AddDays(-AroundDays) is var early && early > today ? early : today;
        var to = quote.CheckOut.AddDays(AroundDays);
        var view = await calendar.GetCalendarAsync(houses.Host, new HostCalendarQuery(from, to, [quote.Property.Id]), ct);
        var taken = view.Items.Where(item => item.PropertyId == quote.Property.Id && CalendarAvailabilityTool.TakesNights(item)).Select(item => (item.From, item.To));
        return CalendarAvailabilityTool.FreePeriods(from, to, taken)
            .Where(period => period.To.DayNumber - period.From.DayNumber >= quote.Nights)
            .OrderBy(period => Math.Min(Math.Abs(period.From.DayNumber - quote.CheckIn.DayNumber), Math.Abs(period.To.DayNumber - quote.CheckOut.DayNumber)))
            .Take(MostPeriods)
            .ToList();
    }

    public static object Describe(StayQuote quote)
    {
        ArgumentNullException.ThrowIfNull(quote);
        return new
        {
            propertyId = quote.Property.Id,
            property = quote.Property.Name,
            checkIn = quote.CheckIn,
            checkOut = quote.CheckOut,
            nights = quote.Nights,
            free = quote.IsFree,
            why = quote.Refusal,
            maxGuests = quote.Property.MaxGuests,
            minNights = quote.Property.MinNights,
            belowMinimum = quote.IsBelowMinimum,
            price = quote.Price is not { } price
                ? null
                : new
                {
                    total = price.TotalPrice,
                    currency = price.Currency,
                    nightlyRate = price.NightlyRate,
                    lodging = price.Lodging.NetTotal,
                    cleaningFee = price.CleaningFee,
                    touristTax = price.TouristTax.AmountOrZero,
                    touristTaxStatus = price.TouristTax.Status,
                },
            portalCalendarHasTheseDates = quote.PortalBlockId is not null,
        };
    }

    private async Task<bool> IsFreeAsync(Guid propertyId, DateOnly checkIn, DateOnly checkOut, CancellationToken ct) =>
        await bookingRecords.IsAvailableAsync(propertyId, Utc(checkIn), Utc(checkOut))
        && !await PropertyICalSyncService.HasOverlappingBlockAsync(db, propertyId, Utc(checkIn), Utc(checkOut), ct);

    private async Task<Guid?> PortalBlockAsync(Guid propertyId, DateOnly checkIn, DateOnly checkOut, CancellationToken ct)
    {
        var (from, to) = (Utc(checkIn), Utc(checkOut));
        return await db.CalendarBlocks.AsNoTracking()
            .Where(block => block.PropertyId == propertyId && block.Source == CalendarBlockSource.ICalImport && block.FeedId != null && block.BookingId == null
                            && block.StartUtc >= from && block.StartUtc < from.AddDays(1) && block.EndUtc >= to && block.EndUtc < to.AddDays(1))
            .Select(block => (Guid?)block.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static string CodeOf(DomainException refused) => refused.Code switch
    {
        BookingErrorCodes.TooManyGuests => NewStayCodes.TooManyGuests,
        BookingErrorCodes.InvalidDates or BookingErrorCodes.CheckInInPast => NewStayCodes.DatesInvalid,
        { } code => code,
        null => AgentReasons.ToolError,
    };

    internal static DateTime Utc(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}
