using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed class BookingsQuoteTool(NewStayDesk desk, AgentToolReach reach) : AgentTool<StayDraft>
{
    public const string Name = "bookings.quote";

    internal const string StayProperties =
        """
            "propertyId": { "type": "string", "format": "uuid" },
            "checkIn": { "type": "string", "format": "date" },
            "checkOut": { "type": "string", "format": "date" },
            "nights": { "type": "integer", "minimum": 1, "maximum": 365, "description": "Instead of checkOut, when the person says how many nights." },
            "adults": { "type": "integer", "minimum": 1, "maximum": 50 },
            "children": { "type": "integer", "minimum": 0, "maximum": 20 },
            "childrenAges": { "type": "array", "items": { "type": "integer", "minimum": 0, "maximum": 17 }, "maxItems": 20, "description": "One age for each child." }
        """;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "booking.read", null,
        $$"""
        {
          "type": "object",
          "properties": {
        {{StayProperties}}
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The real price and availability of a stay that is not booked yet. Call it with what you know: missing lists what still has to be asked, in order. Ask one thing at a time, next is the "
        + "first, and call it again when you have the answers. Without a house "
        + "it lists the free ones with their price. When the nights are taken it gives the nearest free periods and other free houses. It holds nothing.")
    { AsksForData = true };

    protected override async Task<AgentToolResult> ExecuteAsync(StayDraft input, AgentToolCall call, CancellationToken ct)
    {
        var missing = input.Missing();
        var houses = await reach.OfAsync(call, ct);
        if (missing is [NewStayFields.House])
        {
            var free = await desk.FreeHousesAsync(houses, input, null, ct);
            return Done(new { missing, next = missing[0], freeHouses = free.Select(NewStayDesk.Describe).ToList() }, NewStayCodes.HousesFree) with { Need = NewStayQuestions.OfTheStay(input, free, call.Input) };
        }

        if (missing.Count > 0)
            return Done(new { missing, next = missing[0] }, NewStayCodes.DataMissing) with { Need = NewStayQuestions.OfTheStay(input, [], call.Input) };
        if (await desk.HouseAsync(houses, input.PropertyId!.Value, ct) is not { } house)
            return Refused("property_not_found");

        var quote = await desk.QuoteAsync(house, input, ct);
        if (quote.Refusal != NewStayCodes.DatesTaken)
            return Done(new { missing, quote = NewStayDesk.Describe(quote) }, quote.Refusal ?? NewStayCodes.Quoted);

        var near = await desk.NearAsync(houses, quote, ct);
        var others = await desk.FreeHousesAsync(houses, input, house.Id, ct);
        return Done(new
        {
            missing,
            quote = NewStayDesk.Describe(quote),
            freePeriods = near.Select(period => new { from = period.From, to = period.To, nights = period.To.DayNumber - period.From.DayNumber }).ToList(),
            freeHouses = others.Select(NewStayDesk.Describe).ToList(),
        }, NewStayCodes.DatesTaken);
    }
}

public sealed record NewStayInput(
    Guid? PropertyId, DateOnly? CheckIn, DateOnly? CheckOut, int? Nights, int? Adults, int? Children, IReadOnlyList<int>? ChildrenAges,
    string? Channel, string? PriceKind, decimal? Total, Guid? GuestId, string? GuestFirstName, string? GuestLastName, string? GuestEmail, string? GuestPhone, string? Note)
{
    public const string Direct = "direct";
    public const string Calculated = "calculated";
    public const string Agreed = "agreed";

    public bool IsDirect => string.Equals(Channel, Direct, StringComparison.Ordinal);

    public StayDraft Draft => new(PropertyId, CheckIn, CheckOut, Nights, Adults, Children, ChildrenAges);

    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>(Draft.Missing());
        if (Channel is null)
            missing.Add(NewStayFields.Channel);
        if (Total is null || PriceKind is null)
            missing.Add(NewStayFields.Price);
        if (GuestId is null && string.IsNullOrWhiteSpace(GuestFirstName))
            missing.Add(NewStayFields.GuestName);
        if (GuestId is null && string.IsNullOrWhiteSpace(GuestEmail))
            missing.Add(NewStayFields.Email);
        return missing;
    }
}

public sealed partial class BookingsCreateTool(AppDbContext db, NewStayDesk desk, IManualBookingService bookings, AgentToolReach reach) : AgentTool<NewStayInput>
{
    public const string Name = "bookings.create";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.SensitiveWrite, "booking.write", null,
        $$"""
        {
          "type": "object",
          "properties": {
        {{BookingsQuoteTool.StayProperties}},
            "channel": { "enum": ["direct", "airbnb", "bookingCom", "expedia", "vrbo", "tripAdvisor", "agoda"], "description": "direct: the guest wrote, called or came by. A portal only completes a booking its calendar already shows." },
            "priceKind": { "enum": ["calculated", "agreed"], "description": "calculated: the total of bookings.quote. agreed: another total the person said." },
            "total": { "type": "number", "minimum": 0, "maximum": 100000, "description": "The whole price, tourist tax included, as the person saw or said it." },
            "guestId": { "type": "string", "format": "uuid", "description": "A guest CasaZen already knows, instead of name and e-mail." },
            "guestFirstName": { "type": "string", "minLength": 1, "maxLength": 100 },
            "guestLastName": { "type": "string", "maxLength": 100 },
            "guestEmail": { "type": "string", "maxLength": 255, "description": "What the person writes in an answer of this case is hidden from you: leave it out, CasaZen takes it from there." },
            "guestPhone": { "type": "string", "maxLength": 30, "description": "As guestEmail." },
            "note": { "type": "string", "maxLength": 500 }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Always,
        "Writes a new booking for one stay, after the person has read the summary and said yes. Call it with what you know: it refuses with booking.data_missing and the list of what still has to be "
        + "asked; ask for next, one thing at a time. Never fill in a name, an e-mail, a date or a price nobody gave you. It takes no payment.")
    { AsksForData = true };

    protected override async Task<AgentToolResult> ExecuteAsync(NewStayInput given, AgentToolCall call, CancellationToken ct)
    {
        var input = await WithContactsAsync(given, call, ct);
        var missing = input.Missing();
        if (missing.Count > 0 && !call.AskedNow)
            return Lacks(missing, null);

        var houses = await reach.OfAsync(call, ct);
        if (input.Draft.Missing() is { Count: > 0 } unknown)
            return Lacks(missing, NewStayQuestions.OfTheStay(input.Draft, unknown is [NewStayFields.House] ? await desk.FreeHousesAsync(houses, input.Draft, null, ct) : [], call.Input));
        if (await desk.HouseAsync(houses, input.PropertyId!.Value, ct) is not { } house)
            return Refused("property_not_found");
        if (missing.Count > 0)
            return await NextAsync(houses, house, input, missing, call, ct);
        if (await GuestAsync(houses, input, ct) is not { } guest)
            return Refused(NewStayCodes.GuestNotFound) with { Need = NewStayQuestions.UnknownGuest(call.Input) };
        if (guest.Email.Length == 0)
            return Lacks([NewStayFields.Email], NewStayQuestions.Email());
        if (!MailAddress.TryCreate(guest.Email, out var address) || address.Address != guest.Email)
            return Refused(NewStayCodes.EmailInvalid, new { missing = new[] { NewStayFields.Email }, next = NewStayFields.Email }) with { Need = NewStayQuestions.WrongEmail(call.Input) };

        // The same stay for the same guest is the one a first call already wrote, not a second one.
        var (checkIn, checkOut) = (input.Draft.CheckIn!.Value, input.Draft.Departure!.Value);
        if (await WrittenAsync(house, checkIn, checkOut, guest.Email, ct) is { } written)
            return call.DryRun ? Refused(NewStayCodes.AlreadyCreated, new { bookingId = written }) : Created(written, NewStayCodes.AlreadyCreated);

        var quote = await desk.QuoteAsync(house, input.Draft, ct);
        if (RefusalOf(input, quote) is { } refusal)
            return await InsteadAsync(houses, input, quote, refusal, call, ct);
        if (quote.Price is { TouristTax.Status: TouristTaxQuoteStatus.ChildAgesRequired } or { Supplements.ChildAgesRequired: true })
            return Lacks([NewStayFields.ChildrenAges], NewStayQuestions.Ages(input.Draft, call.Input));

        var total = decimal.Round(input.Total!.Value, 2, MidpointRounding.AwayFromZero);
        if (input.IsDirect && input.PriceKind == NewStayInput.Calculated && total != decimal.Round(quote.Price!.TotalPrice, 2, MidpointRounding.AwayFromZero))
            return Refused(NewStayCodes.PriceChanged, NewStayDesk.Describe(quote)) with { Need = NewStayQuestions.Price(quote, isFromAPortal: false, call.Input) with { Again = true } };

        var confirmation = new AgentConfirmationRequest(quote.IsBelowMinimum && input.IsDirect ? NewStayCodes.BelowMinimum : Name, null, null, FactsOf(house, quote, guest, input, total), null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, NewStayCodes.Created, Confirmation: confirmation);

        try
        {
            var result = await bookings.CreateAsync(
                new ManualBookingInput(
                    house, NewStayDesk.Utc(checkIn), NewStayDesk.Utc(checkOut), input.Adults!.Value, input.Draft.ChildrenCount, input.ChildrenAges ?? [], guest, input.Note, total,
                    PriceNote: null, input.IsDirect ? null : quote.PortalBlockId, SourceOf(input.Channel!)),
                ct);
            return Created(result.Booking.Id, NewStayCodes.Created) with { Confirmation = confirmation };
        }
        catch (DomainConflictException taken) when (taken.Code is BookingErrorCodes.DatesUnavailable or OtaStayErrorCodes.OverlapsBooking or OtaStayErrorCodes.AlreadyConverted)
        {
            return await InsteadAsync(houses, input, quote, NewStayCodes.DatesTaken, call, ct) with { Output = null };
        }
    }

    // The stay is complete and something else is not: who answers now learns at once that it cannot be booked, and not after all the other questions.
    private async Task<AgentToolResult> NextAsync(HouseScope houses, Property house, NewStayInput input, IReadOnlyList<string> missing, AgentToolCall call, CancellationToken ct)
    {
        var quote = await desk.QuoteAsync(house, input.Draft, ct);
        return RefusalOf(input, quote) is { } refusal
            ? await InsteadAsync(houses, input, quote, refusal, call, ct)
            : Lacks(missing, NewStayQuestions.OfTheBooking(missing[0], quote, input is { Channel: not null, IsDirect: false }, call.Input));
    }

    // Until the person says where the booking comes from, nights taken by the calendar of a portal can be the very stay it completes.
    private static string? RefusalOf(NewStayInput input, StayQuote quote) => input switch
    {
        { Channel: null } when quote.PortalBlockId is not null => null,
        { Channel: null } or { IsDirect: true } => quote.Refusal,
        _ => quote.PortalBlockId is null ? NewStayCodes.PortalSendsIt : null,
    };

    private async Task<AgentToolResult> InsteadAsync(HouseScope houses, NewStayInput input, StayQuote quote, string refusal, AgentToolCall call, CancellationToken ct) =>
        Refused(refusal, NewStayDesk.Describe(quote)) with
        {
            Need = call.AskedNow ? await NewStayQuestions.InsteadOfAsync(desk, houses, input, quote, refusal, call.Input, ct) : null,
        };

    private static AgentToolResult Lacks(IReadOnlyList<string> missing, AgentToolNeed? need) => Refused(NewStayCodes.DataMissing, new { missing, next = missing[0] }) with { Need = need };

    private static AgentToolResult Created(Guid bookingId, string reason) => Done(new { bookingId }, reason) with { Evidence = StayChangeDesk.Evidence(bookingId) };

    // The AI reads «[email]» in the place of an address, and could not give it back: a contact it writes by itself is one nobody gave it. The one the person wrote last in this run is the
    // right one, because a correction comes after the mistake.
    private async Task<NewStayInput> WithContactsAsync(NewStayInput input, AgentToolCall call, CancellationToken ct)
    {
        if (call.RunId is not { } runId)
            return input;

        var answers = await AgentRunAnswers.NewestFirstAsync(db, call.OrgId, runId, ct);
        string? Written(string? given, Regex contact, string hidden)
        {
            var written = answers.SelectMany(answer => contact.Matches(answer).Select(match => match.Value).Reverse()).Where(value => AgentPromptPatterns.Scrub(value) == hidden).ToList();
            return written.Find(value => string.Equals(value, given?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? written.FirstOrDefault();
        }

        return input with
        {
            GuestEmail = Written(input.GuestEmail, Email(), AgentPromptPatterns.Email),
            GuestPhone = Written(input.GuestPhone, Phone(), AgentPromptPatterns.Phone),
        };
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9\-]{1,64}(?:\.[A-Za-z0-9\-]{2,64})+", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Email();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:\+|00)?\d(?:[ .\-/()]{0,2}\d){6,14}(?![\p{L}\p{N}])", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Phone();

    private async Task<ManualBookingGuest?> GuestAsync(HouseScope houses, NewStayInput input, CancellationToken ct)
    {
        if (input.GuestId is not { } id)
        {
            var (first, last) = NameOf(input);
            return new ManualBookingGuest(first, last, input.GuestEmail!.Trim(), input.GuestPhone?.Trim(), null);
        }

        // Only a guest of a stay this person can open: knowing an identifier is not enough to read who it is.
        var stays = db.Bookings.AsNoTracking().Where(booking => booking.OrgId == houses.Host.OrgId && booking.GuestId == id).InScope(houses.Host);
        if (houses.PropertyIds is { } only)
            stays = stays.Where(booking => only.Contains(booking.PropertyId));
        var known = await stays
            .Where(booking => !booking.Guest.IsDeleted && booking.Guest.DataAnonymizedDate == null)
            .Select(booking => new { booking.Guest.FirstName, booking.Guest.LastName, booking.Guest.Email, booking.Guest.PhoneNumber, booking.Guest.Country })
            .FirstOrDefaultAsync(ct);
        return known is null
            ? null
            : new ManualBookingGuest(known.FirstName, known.LastName, input.GuestEmail?.Trim() is { Length: > 0 } email ? email : known.Email, input.GuestPhone?.Trim() ?? known.PhoneNumber, known.Country);
    }

    // The AI knows a guest of the organization by one placeholder, which comes back as the whole name in one piece.
    private static (string First, string? Last) NameOf(NewStayInput input)
    {
        var first = input.GuestFirstName!.Trim();
        return input.GuestLastName?.Trim() is { Length: > 0 } last ? (first, last)
            : first.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [var name, var rest] ? (name, rest)
            : (first, null);
    }

    private async Task<Guid?> WrittenAsync(Property house, DateOnly checkIn, DateOnly checkOut, string email, CancellationToken ct)
    {
        var (from, to, address) = (NewStayDesk.Utc(checkIn), NewStayDesk.Utc(checkOut), email.ToUpperInvariant());
        return await db.Bookings.AsNoTracking()
            .Where(booking => booking.OrgId == house.OrgId && booking.PropertyId == house.Id && booking.Status != BookingStatus.Cancelled
                              && booking.CheckInDate >= from && booking.CheckInDate < from.AddDays(1) && booking.CheckOutDate >= to && booking.CheckOutDate < to.AddDays(1)
                              && booking.Guest.Email.ToUpper() == address)
            .Select(booking => (Guid?)booking.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static BookingSource? SourceOf(string channel) =>
        Enum.TryParse<BookingSource>(channel, ignoreCase: true, out var source) && FiscalCopy.IsOtaBookingSource(source) ? source : null;

    private static Dictionary<string, string> FactsOf(Property house, StayQuote quote, ManualBookingGuest guest, NewStayInput input, decimal total)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["house"] = house.Name,
            ["from"] = StayChangeDesk.Short(quote.CheckIn),
            ["to"] = StayChangeDesk.Short(quote.CheckOut),
            ["nights"] = quote.Nights.ToString(CultureInfo.InvariantCulture),
            ["guests"] = (input.Adults!.Value + input.Draft.ChildrenCount).ToString(CultureInfo.InvariantCulture),
            ["total"] = AgentAmounts.Format(total, house.Currency),
            ["guest"] = $"{guest.FirstName} {guest.LastName}".Trim(),
            ["email"] = guest.Email,
        };
        if (house.MinNights is { } minimum)
            facts["limit"] = minimum.ToString(CultureInfo.InvariantCulture);
        return facts;
    }
}

public sealed record BookingsListInput(
    BookingListView? View, DateOnly? ArrivalFrom, DateOnly? ArrivalTo, Guid? PropertyId, IReadOnlyList<BookingChannel>? Channels, string? CheckIn, string? Text);

public sealed class BookingsListTool(IBookingSearchService bookings, AgentToolReach reach) : AgentTool<BookingsListInput>
{
    public const string Name = "bookings.list";

    private const int Shown = 20;
    private const string Page = "/app/short-rent/bookings";

    // The choices of the filter «check-in» of the page.
    private static readonly Dictionary<string, HostTodayCheckInState[]> CheckIns = new(StringComparer.Ordinal)
    {
        ["done"] = [HostTodayCheckInState.Completed],
        ["waiting"] = [HostTodayCheckInState.Sent, HostTodayCheckInState.InProgress],
        ["toSend"] = [HostTodayCheckInState.NotSent, HostTodayCheckInState.Expired],
    };

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": {
            "view": { "enum": ["all", "toConfirm", "upcoming", "inProgress", "completed", "cancelled"], "description": "all when missing: the cancelled ones are in it too." },
            "arrivalFrom": { "type": "string", "format": "date" },
            "arrivalTo": { "type": "string", "format": "date", "description": "This day included." },
            "propertyId": { "type": "string", "format": "uuid" },
            "channels": { "type": "array", "items": { "enum": ["direct", "manual", "airbnb", "bookingCom", "expedia", "vrbo", "tripAdvisor", "agoda", "other"] }, "maxItems": 9 },
            "checkIn": { "enum": ["done", "waiting", "toSend"], "description": "The online check-in: done, sent and waited for, still to send." },
            "text": { "type": "string", "maxLength": 100, "description": "A name or a booking code, only when the person said it." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "A list of bookings with the same filters as the bookings page: how many, and the first ones without the names of the guests. The person opens the page with these filters already set, reads "
        + "the names there and downloads the file.");

    protected override async Task<AgentToolResult> ExecuteAsync(BookingsListInput input, AgentToolCall call, CancellationToken ct)
    {
        if (input is { ArrivalFrom: { } first, ArrivalTo: { } last } && first > last)
            return Refused(AgentReasons.ToolInputInvalid);

        var houses = await reach.OfAsync(call, ct);
        var criteria = new BookingSearchCriteria(
            Query: input.Text, PageSize: Shown, ArrivalFrom: input.ArrivalFrom, ArrivalTo: input.ArrivalTo, View: input.View ?? BookingListView.All,
            Channels: input.Channels is { Count: > 0 } channels ? channels : null,
            CheckInStates: input.CheckIn is { } state ? CheckIns[state] : null,
            Sort: new BookingSort(BookingSortKey.CheckIn));
        var found = new List<Booking>();
        var total = 0;
        foreach (var house in houses.Ask(input.PropertyId))
        {
            var page = await bookings.SearchAsync(houses.Host, criteria with { PropertyId = house }, ct);
            found.AddRange(page.Items);
            total += page.TotalCount;
        }

        return Done(new { total, bookings = found.OrderBy(booking => booking.CheckInDate).ThenBy(booking => booking.Id).Take(Shown).Select(BookingFacts.Of).ToList() }) with
        {
            Evidence = [new AgentEvidence("list", AddressOf(input))],
        };
    }

    /// <summary>The page with the same filters. What the person sees and downloads there follows its own permissions.</summary>
    internal static string AddressOf(BookingsListInput input)
    {
        var query = new List<string> { $"chip={Word(input.View ?? BookingListView.All)}" };
        if (input.PropertyId is { } house)
            query.Add($"f_property={house:D}");
        if (input.ArrivalFrom is not null || input.ArrivalTo is not null)
            query.Add($"f_arrival={input.ArrivalFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}..{input.ArrivalTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (input.Channels is { Count: > 0 } channels)
            query.Add($"f_channel={string.Join(',', channels.Distinct())}");
        if (input.CheckIn is { } state)
            query.Add($"f_checkin={state}");
        if (!string.IsNullOrWhiteSpace(input.Text))
            query.Add($"q={Uri.EscapeDataString(input.Text.Trim())}");
        return $"{Page}?{string.Join('&', query)}";
    }

    private static string Word(BookingListView view) => $"{char.ToLowerInvariant(view.ToString()[0])}{view.ToString()[1..]}";
}
