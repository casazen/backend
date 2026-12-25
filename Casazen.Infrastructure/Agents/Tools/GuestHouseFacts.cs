using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public static class GuestToolCodes
{
    public const string NoMessage = "guests.no_message";
    public const string MessageRead = "guests.message_read";
    public const string MessageUnclear = "guests.message_unclear";
    public const string Replied = "guests.replied";
    public const string ReplyUnconfirmed = "guests.reply_unconfirmed";
    public const string ReplyNotSent = "guests.reply_not_sent";
    public const string AlreadyAnswered = "guests.already_answered";
    public const string PersonAnswers = "guests.person_answers";
    public const string Answered = "guests.answered";
    public const string WaitsForAnswer = "guests.waits_for_answer";
}

/// <summary>The facts of a house and of a stay that may be told to the guest of that stay. An answer is checked against the same facts it was written from.</summary>
public sealed partial class GuestHouseFacts(AppDbContext db, GuestHouseGuideStorage guides)
{
    public const string Stay = "stay";
    public const string Arrival = "arrival";
    public const string Departure = "departure";
    public const string Directions = "directions";
    public const string House = "house";
    public const string Leaving = "leaving";
    public const string Parking = "parking";
    public const string LocalTips = "localTips";
    public const string Wifi = "wifi";
    public const string Access = "access";
    public const string Pets = "pets";
    public const string Smoking = "smoking";
    public const string Amenities = "amenities";

    // Never the words themselves: they open the house or its network, and the guest reads them in the portal when they may.
    private const string InPortal = "It is in the guide of the stay, in the guest portal, for the guest only.";

    public static IReadOnlyList<string> Keys { get; } = [Stay, Arrival, Departure, Directions, House, Leaving, Parking, LocalTips, Wifi, Access, Pets, Smoking, Amenities];

    public async Task<IReadOnlyList<GuestReplyFact>?> ReadAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Property).FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);
        if (booking is null)
            return null;

        var house = booking.Property;
        var guide = guides.Read(house.Id, house.GuestHouseGuideJson);
        var times = await AgreedStayTimes.ForBookingAsync(db, orgId, bookingId, house.CheckInFrom, house.CheckOutBy, ct);
        var (adults, children) = BookingGuestCounts.Of(booking);
        var (checkIn, checkOut) = (DateOnly.FromDateTime(booking.CheckInDate), DateOnly.FromDateTime(booking.CheckOutDate));

        var facts = new List<GuestReplyFact>
        {
            new(Stay, string.Create(CultureInfo.InvariantCulture, $"Arrival {checkIn:yyyy-MM-dd}, departure {checkOut:yyyy-MM-dd}, {checkOut.DayNumber - checkIn.DayNumber} nights, {adults} adults, {children} children.")),
            new(Arrival, Join($"The guests may enter from {Hour(times.Arrival)} on.", guide.CheckInHours), [GuestRequestTopics.EarlyCheckIn]),
            new(Departure, Join($"The guests leave by {Hour(times.Departure)}.", guide.CheckOutHours), [GuestRequestTopics.LateCheckOut]),
        };
        Add(facts, Directions, guide.Arrival, GuestRequestTopics.Directions);
        Add(facts, House, Join(house.HouseRules, guide.House));
        Add(facts, Leaving, guide.Departure);
        Add(facts, Parking, guide.Parking, GuestRequestTopics.Parking);
        Add(facts, LocalTips, guide.LocalTips);
        if (!string.IsNullOrWhiteSpace(guide.Wifi))
            facts.Add(new GuestReplyFact(Wifi, InPortal, [GuestRequestTopics.Wifi]));
        if (!string.IsNullOrWhiteSpace(guide.Access))
            facts.Add(new GuestReplyFact(Access, InPortal, [GuestRequestTopics.SelfCheckIn]));
        if (house.PetsPolicy is { } pets)
            facts.Add(new GuestReplyFact(Pets, $"Pets: {pets}.", [GuestRequestTopics.Pets]));
        if (house.SmokingPolicy is { } smoking)
            facts.Add(new GuestReplyFact(Smoking, $"Smoking: {smoking}."));
        if (house.Amenities.Count > 0)
            facts.Add(new GuestReplyFact(Amenities, $"{string.Join(", ", house.Amenities)}.", TopicsOf(house.Amenities)));
        return facts;
    }

    // What is in a house answers whether it is there, never what it costs: the parking of the list may be paid for.
    private static IReadOnlyCollection<string> TopicsOf(IEnumerable<PropertyAmenity> amenities) =>
        amenities.SelectMany(amenity => GuestRequestTopics.Of(Capitals().Replace(amenity.ToString(), " "))).ToHashSet(StringComparer.Ordinal);

    private static void Add(List<GuestReplyFact> facts, string key, string? text, string? topic = null)
    {
        if (Tellable(text) is { Length: > 0 } told)
            facts.Add(new GuestReplyFact(key, told, topic is null ? null : [topic]));
    }

    private static string Join(string? first, string? second) => string.Join('\n', new[] { Tellable(first), Tellable(second) }.Where(text => text.Length > 0));

    // A host may have written a phone number or a code among the directions: that sentence stays out.
    internal static string Tellable(string? text) => string.IsNullOrWhiteSpace(text)
        ? string.Empty
        : string.Join('\n', Sentences().Split(text.Trim()).Where(sentence => sentence.Length > 0
            && AgentMemoryGuard.Refuse(sentence) is not (AgentMemoryGuard.Contact or AgentMemoryGuard.Access or AgentMemoryGuard.Payment or AgentMemoryGuard.Document)
            && !MessageChannelRules.ContainsContactDetails(sentence)));

    private static string Hour(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"(?<=[.!?])\s+|\n+", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Sentences();

    [GeneratedRegex(@"(?<!^)(?=[A-Z])", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Capitals();
}
