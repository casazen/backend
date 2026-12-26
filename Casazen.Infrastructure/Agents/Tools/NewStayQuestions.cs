using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>What a person who wants a new booking is asked, one thing at a time: what is missing, and what was given and cannot be used, with what can take its place.</summary>
internal static class NewStayQuestions
{
    private const int MostProposals = 3;

    private static readonly string[] StayOfTheQuote = ["checkIn", "checkOut", "nights"];

    private static readonly (string Channel, string Name, string[] Words)[] Portals =
    [
        ("airbnb", "Airbnb", ["airbnb"]),
        ("bookingCom", "Booking.com", ["booking", "com"]),
        ("expedia", "Expedia", ["expedia"]),
        ("vrbo", "Vrbo", ["vrbo", "homeaway"]),
        ("tripAdvisor", "Tripadvisor", ["tripadvisor", "trip", "advisor"]),
        ("agoda", "Agoda", ["agoda"]),
    ];

    /// <param name="free">The houses to propose, when the house is all that is missing.</param>
    public static AgentToolNeed OfTheStay(StayDraft draft, IReadOnlyList<StayQuote> free, JsonElement given) => draft.Missing()[0] switch
    {
        NewStayFields.House => new AgentToolNeed(AgentToolNeedKind.House, "propertyId", AgentStayTexts.Say(free.Count > 0 ? "StayAskFreeHouse" : "StayAskHouse")) { Choices = [.. free.Take(MostProposals).Select(InAnotherHouse)] },
        NewStayFields.CheckIn => Arrival(AgentStayTexts.Say("StayAskCheckIn")),
        NewStayFields.CheckOut => new AgentToolNeed(AgentToolNeedKind.DayOrNumber, "checkOut", AgentStayTexts.Say("StayAskCheckOut")) { OtherArguments = ["nights"], After = draft.CheckIn },
        NewStayFields.Guests => new AgentToolNeed(AgentToolNeedKind.People, "adults", AgentStayTexts.Say("StayAskGuests")) { OtherArguments = ["children", "childrenAges"] },
        _ => Ages(draft, given),
    };

    public static AgentToolNeed OfTheBooking(string field, StayQuote quote, bool isFromAPortal, JsonElement given) => field switch
    {
        NewStayFields.Channel => new AgentToolNeed(AgentToolNeedKind.Choice, "channel", AgentStayTexts.Say("StayAskChannel"))
        {
            Choices = [Direct(), .. Portals.Select(portal => new AgentToolNeedChoice(portal.Name, AgentJson.ToElement(new { channel = portal.Channel })) { Words = portal.Words })],
        },
        NewStayFields.Price => Price(quote, isFromAPortal, given),
        NewStayFields.GuestName => GuestName(AgentStayTexts.Say("StayAskGuestName")),
        _ => Email(),
    };

    public static AgentToolNeed Price(StayQuote quote, bool isFromAPortal, JsonElement given) => new(
        AgentToolNeedKind.Amount, "total",
        isFromAPortal || quote.Price is null
            ? AgentStayTexts.Say("StayAskPortalPrice")
            : AgentStayTexts.Say("StayAskPrice", StayChangeDesk.Short(quote.CheckIn), StayChangeDesk.Short(quote.CheckOut), TotalOf(quote)))
    {
        Input = AgentToolInput.With(AgentToolInput.Without(given, "total"), new { priceKind = NewStayInput.Agreed }),
        Currency = quote.Property.Currency,
        Choices = isFromAPortal || quote.Price is not { } price
            ? []
            : [new AgentToolNeedChoice(AgentStayTexts.Say("StayPriceIsRight", TotalOf(quote)), AgentJson.ToElement(new { priceKind = NewStayInput.Calculated, total = price.TotalPrice }))],
    };

    public static AgentToolNeed Ages(StayDraft draft, JsonElement given) => draft.ChildrenAges is { Count: > 0 } ages && ages.Count != draft.ChildrenCount
        ? new AgentToolNeed(AgentToolNeedKind.Numbers, "childrenAges", AgentStayTexts.Say("StayAgesNotAll", draft.ChildrenCount)) { Input = AgentToolInput.Without(given, "childrenAges"), Again = true }
        : new AgentToolNeed(AgentToolNeedKind.Numbers, "childrenAges", AgentStayTexts.Say("StayAskChildrenAges"));

    public static AgentToolNeed Email() => new(AgentToolNeedKind.Email, "guestEmail", AgentStayTexts.Say("StayAskEmail")) { OtherArguments = ["guestPhone"] };

    public static AgentToolNeed WrongEmail(JsonElement given) =>
        Email() with { Question = AgentStayTexts.Say("StayEmailInvalid"), Input = AgentToolInput.Without(given, "guestEmail"), Again = true };

    public static AgentToolNeed UnknownGuest(JsonElement given) =>
        GuestName(AgentStayTexts.Say("StayGuestNotFound")) with { Input = AgentToolInput.Without(given, "guestId"), Again = true };

    /// <summary>What takes the place of a stay that cannot be booked, or <c>null</c> when the reason is not one an answer can change.</summary>
    public static async Task<AgentToolNeed?> InsteadOfAsync(NewStayDesk desk, HouseScope houses, NewStayInput input, StayQuote quote, string refusal, JsonElement given, CancellationToken ct)
    {
        var draft = input.Draft;
        switch (refusal)
        {
            case NewStayCodes.DatesTaken:
                var periods = await desk.NearAsync(houses, quote, ct);
                var others = await desk.FreeHousesAsync(houses, draft, quote.Property.Id, ct);
                IReadOnlyList<AgentToolNeedChoice> instead = [.. periods.Take(MostProposals).Select(period => InAnotherPeriod(quote, period)), .. others.Take(MostProposals).Select(InAnotherHouse)];
                return Arrival(AgentStayTexts.Say(instead.Count > 0 ? "StayTaken" : "StayTakenNoOther", quote.Property.Name)) with
                {
                    Input = AgentToolInput.With(WithoutItsPrice(AgentToolInput.Without(given, StayOfTheQuote)), new { nights = quote.Nights }),
                    Choices = instead,
                    Again = true,
                };
            case NewStayCodes.DatesInvalid:
                return Arrival(AgentStayTexts.Say("StayDatesInvalid")) with { Input = WithoutItsPrice(AgentToolInput.Without(given, "checkIn", "checkOut")), Again = true };
            case NewStayCodes.TooManyGuests:
                return new AgentToolNeed(AgentToolNeedKind.People, "adults", AgentStayTexts.Say("StayTooManyGuests", quote.Property.Name, quote.Property.MaxGuests))
                {
                    OtherArguments = ["children", "childrenAges"],
                    Input = WithoutItsPrice(AgentToolInput.Without(given, "adults", "children", "childrenAges")),
                    Choices = [.. (await desk.FreeHousesAsync(houses, draft, quote.Property.Id, ct)).Take(MostProposals).Select(InAnotherHouse).Select(choice => WithTheGuests(choice, given))],
                    Again = true,
                };
            case NewStayCodes.PortalSendsIt:
                return new AgentToolNeed(AgentToolNeedKind.Choice, "channel", AgentStayTexts.Say("StayPortalSendsIt", Portals.First(portal => portal.Channel == input.Channel).Name))
                {
                    Input = AgentToolInput.Without(given, "channel"),
                    Choices = [Direct()],
                    Again = true,
                };
            default:
                return null;
        }
    }

    private static AgentToolNeed Arrival(string question) => new(AgentToolNeedKind.Day, "checkIn", question) { OtherArguments = ["checkOut"] };

    private static AgentToolNeed GuestName(string question) => new(AgentToolNeedKind.PersonName, "guestFirstName", question) { OtherArguments = ["guestId"] };

    private static AgentToolNeedChoice Direct() =>
        new(AgentStayTexts.Say("StayChannelDirect"), AgentJson.ToElement(new { channel = NewStayInput.Direct }), AgentStayTexts.Say("StayChannelDirectDetail"))
        {
            Words = AgentStayTexts.Say("StayChannelDirectWords").Split(' '),
            Labels = [AgentStayTexts.Get("StayChannelDirect", "it"), AgentStayTexts.Get("StayChannelDirect", "en")],
        };

    private static AgentToolNeedChoice InAnotherHouse(StayQuote quote) => new(
        quote.Property.Name,
        AgentJson.ToElement(new { propertyId = quote.Property.Id, checkIn = quote.CheckIn, checkOut = quote.CheckOut }),
        AgentStayTexts.Say("StayPeriodPrice", StayChangeDesk.Short(quote.CheckIn), StayChangeDesk.Short(quote.CheckOut), TotalOf(quote)));

    // As many nights as the person wanted, in the part of the free period that is nearest to the days they said.
    private static AgentToolNeedChoice InAnotherPeriod(StayQuote quote, (DateOnly From, DateOnly To) period)
    {
        var last = period.To.AddDays(-quote.Nights);
        var from = quote.CheckIn < period.From ? period.From : quote.CheckIn > last ? last : quote.CheckIn;
        var to = from.AddDays(quote.Nights);
        return new AgentToolNeedChoice(AgentStayTexts.Say("StayPeriod", StayChangeDesk.Short(from), StayChangeDesk.Short(to)), AgentJson.ToElement(new { checkIn = from, checkOut = to }), quote.Property.Name);
    }

    private static AgentToolNeedChoice WithTheGuests(AgentToolNeedChoice choice, JsonElement given) => choice with
    {
        Input = AgentToolInput.With(choice.Input, given.EnumerateObject().Where(member => member.Name is "adults" or "children" or "childrenAges").ToDictionary(member => member.Name, member => member.Value)),
    };

    // The total CasaZen calculated was the one of that stay: the one two people agreed on is still theirs.
    private static JsonElement WithoutItsPrice(JsonElement given) =>
        given.TryGetProperty("priceKind", out var kind) && kind.ValueEquals(NewStayInput.Calculated) ? AgentToolInput.Without(given, "priceKind", "total") : given;

    private static string TotalOf(StayQuote quote) => AgentAmounts.Format(quote.Price!.TotalPrice, quote.Price.Currency);
}
