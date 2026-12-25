using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Messages.Contracts;
using Casazen.Core.Repositories;
using Microsoft.Extensions.Caching.Memory;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record GuestMessageFacts(
    string Request, int? Nights, DateOnly? Arrival, DateOnly? Departure, int? Adults, int? Children, IReadOnlyList<string>? Topics, string? Language, bool? Urgent, bool? AboutMoney);

public sealed class GuestReadMessageTool(
    IBookingRepository bookings, IGuestConversationDesk conversations, IUntrustedReader reader, AgentToolReach reach, IMemoryCache readings) : AgentTool<BookingInput>
{
    public const string Name = "guests.read_message";

    private const int MostCharacters = 4_000;

    private static readonly TimeSpan ReadingLasts = TimeSpan.FromMinutes(30);

    // What a stranger can say to an agent: one word of these lists, a number or a date. No text of theirs goes further.
    private static readonly string Answer =
        $$"""
        {
          "type": "object",
          "properties": {
            "request": {
              "enum": ["extend", "shorten", "move", "guests", "cancel", "question", "problem", "thanks", "other"],
              "description": "What the guest wants. extend: stay longer or come earlier. shorten: leave earlier or come later. move: other dates. guests: more or fewer people. cancel: give up the stay or the money back. question: about the house or the stay. problem: something is wrong or broken."
            },
            "nights": { "anyOf": [{ "type": "integer", "minimum": 1, "maximum": 30 }, { "type": "null" }], "description": "How many nights more or fewer, when the guest says a number." },
            "arrival": { "anyOf": [{ "type": "string", "format": "date" }, { "type": "null" }], "description": "The new arrival, only when the guest names it." },
            "departure": { "anyOf": [{ "type": "string", "format": "date" }, { "type": "null" }], "description": "The new departure, only when the guest names it." },
            "adults": { "anyOf": [{ "type": "integer", "minimum": 1, "maximum": 50 }, { "type": "null" }] },
            "children": { "anyOf": [{ "type": "integer", "minimum": 0, "maximum": 20 }, { "type": "null" }] },
            "topics": { "type": "array", "items": { "enum": [{{string.Join(", ", GuestRequestTopics.All.Select(topic => $"\"{topic}\""))}}] }, "maxItems": 8 },
            "language": { "enum": ["it", "en", "de", "fr", "es", "other"] },
            "urgent": { "type": "boolean", "description": "True only when somebody is in danger, locked out, or something is breaking now." },
            "aboutMoney": { "type": "boolean", "description": "True when the guest asks for a discount, a refund or complains about a price." }
          },
          "required": ["request", "language"],
          "additionalProperties": false
        }
        """;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": { "bookingId": { "type": "string", "format": "uuid" } },
          "required": ["bookingId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "What the guest of this stay wrote and nobody has answered yet, as a kind of request, nights, dates and topics. The words of the guest are never returned. personNeeded means that a "
        + "person has to answer.");

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await bookings.GetByIdAsync(input.BookingId) is not { } booking || booking.OrgId != call.OrgId)
            return Refused(StayToolCodes.BookingNotFound);

        var houses = await reach.OfAsync(call, ct);
        if (await conversations.ReadAsync(houses.Host, booking.Id, ct) is not { Unanswered.Count: > 0 } conversation)
            return Refused(GuestToolCodes.NoMessage);

        var words = string.Join('\n', conversation.Unanswered);
        if (words.Length > MostCharacters)
            words = words[^MostCharacters..];
        var about = string.Create(CultureInfo.InvariantCulture,
            $"Written on {conversation.WrittenAt:dddd yyyy-MM-dd} by a guest whose stay is from {booking.CheckInDate:yyyy-MM-dd} to {booking.CheckOutDate:yyyy-MM-dd}.\n{words}");
        if (await UnderstandAsync(call.OrgId, words, about, ct) is not { } facts)
            return Refused(GuestToolCodes.MessageUnclear);

        // The closed list of words finds what the reading missed: a topic is answered or refused, never lost.
        var topics = (facts.Topics ?? []).Concat(GuestRequestTopics.Of(words)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return Done(new
        {
            request = facts.Request,
            nights = facts.Nights,
            arrival = facts.Arrival,
            departure = facts.Departure,
            adults = facts.Adults,
            children = facts.Children,
            topics,
            language = facts.Language,
            urgent = facts.Urgent == true,
            personNeeded = facts.Urgent == true || facts.AboutMoney == true || facts.Request is "cancel" or "problem",
            writtenAt = HouseTime.Of(conversation.WrittenAt, booking.Property.Timezone),
        }, GuestToolCodes.MessageRead);
    }

    // Two flows that follow the same guest, or two versions tried on the same case, read the same words: the closed answer is kept for a while, the words are not.
    private async Task<GuestMessageFacts?> UnderstandAsync(Guid orgId, string words, string about, CancellationToken ct)
    {
        if (GuestCourtesy.LanguageOf(words) is { } language)
            return new GuestMessageFacts("thanks", null, null, null, null, null, null, language, false, false);

        var key = $"agents:guest-message:{orgId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(about)))}";
        if (readings.TryGetValue(key, out GuestMessageFacts? known) && known is not null)
            return known;

        var facts = await reader.ReadAsync(orgId, about, Answer, AgentTokenPurposes.Agents, ct) is { } answer ? answer.Deserialize<GuestMessageFacts>(AgentJson.Options) : null;
        return facts is null ? null : readings.Set(key, facts, ReadingLasts);
    }
}

public sealed class GuestHouseInfoTool(GuestHouseFacts facts) : AgentTool<BookingInput>
{
    public const string Name = "guests.house_info";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": { "bookingId": { "type": "string", "format": "uuid" } },
          "required": ["bookingId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "What may be told to the guest of this stay, one fact per key: dates, hours, directions, rules of the house, parking, pets, what is in the house. A key that is not there is not "
        + "known: say so, never guess. Codes and passwords are never returned.");

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct) =>
        await facts.ReadAsync(call.OrgId, input.BookingId, ct) is { } known
            ? Done(new { bookingId = input.BookingId, facts = known.Select(fact => new { key = fact.Key, text = fact.Text }).ToList() })
            : Refused(StayToolCodes.BookingNotFound);
}

public sealed record GuestReplyInput(Guid BookingId, string Text, IReadOnlyList<string>? Facts);

public sealed class GuestReplyTool(GuestHouseFacts houseFacts, IGuestConversationDesk conversations, IBookingRepository bookings, AgentToolReach reach, TimeProvider clock) : AgentTool<GuestReplyInput>
{
    public const string Name = "guests.reply";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "booking.write", null,
        $$"""
        {
          "type": "object",
          "properties": {
            "bookingId": { "type": "string", "format": "uuid" },
            "text": { "type": "string", "minLength": 1, "maxLength": {{GuestReplyGuard.MaxLength}}, "description": "The whole answer, in the language of the guest. No name, no link, no contact." },
            "facts": {
              "type": "array",
              "items": { "enum": [{{string.Join(", ", GuestHouseFacts.Keys.Select(key => $"\"{key}\""))}}] },
              "maxItems": 13,
              "description": "The keys of guests.house_info the answer is written from. Every hour, date, number and price of the text must be in them."
            }
          },
          "required": ["bookingId", "text"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Answers the last message of the guest of this stay, once. CasaZen refuses an answer with a price, an hour, a date, a number or a promise that is not in the facts, and when a "
        + "person or somebody else has already answered.");

    protected override async Task<AgentToolResult> ExecuteAsync(GuestReplyInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await bookings.GetByIdAsync(input.BookingId) is not { } booking || booking.OrgId != call.OrgId || await houseFacts.ReadAsync(call.OrgId, booking.Id, ct) is not { } known)
            return Refused(StayToolCodes.BookingNotFound);

        var houses = await reach.OfAsync(call, ct);
        if (await conversations.ReadAsync(houses.Host, booking.Id, ct) is not { } conversation)
            return Refused(GuestToolCodes.NoMessage);

        var text = input.Text.Trim();
        if (conversation.Answer is { } answer)
        {
            return answer.Key == conversation.AnswerKey && answer.Text == text
                ? Sent(booking.Id)
                : Refused(GuestToolCodes.AlreadyAnswered);
        }

        if (call.RunId is not null && conversation.IsHeldByPerson(clock.GetUtcNow().UtcDateTime))
            return Refused(GuestToolCodes.PersonAnswers);

        var used = known.Where(fact => input.Facts?.Contains(fact.Key, StringComparer.Ordinal) == true).ToList();
        if (GuestReplyGuard.Violation(text, used) is { } violation)
            return Refused(violation, new { knownFacts = known.Select(fact => fact.Key).ToList() });

        var confirmation = new AgentConfirmationRequest(Name, null, null, new Dictionary<string, string>(StringComparer.Ordinal) { ["house"] = booking.Property.Name, ["text"] = text }, null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, GuestToolCodes.Replied, Confirmation: confirmation);

        return await conversations.AnswerAsync(houses.Host, conversation, text, ct) switch
        {
            GuestAnswerOutcome.Sent => Sent(booking.Id) with { Confirmation = confirmation },
            GuestAnswerOutcome.AlreadyAnswered => Refused(GuestToolCodes.AlreadyAnswered),
            GuestAnswerOutcome.Unconfirmed => Refused(GuestToolCodes.ReplyUnconfirmed),
            _ => Refused(GuestToolCodes.ReplyNotSent),
        };
    }

    private static AgentToolResult Sent(Guid bookingId) => Done(new { bookingId, notice = "reply" }, GuestToolCodes.Replied) with { Evidence = StayChangeDesk.Evidence(bookingId) };
}
