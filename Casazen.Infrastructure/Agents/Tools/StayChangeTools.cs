using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Messages.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.GuestPortal;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed class StayCheckChangeTool(StayChangeDesk desk) : AgentTool<StayChangeInput>
{
    public const string Name = "stays.check_change";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "booking.read", null, StayChangeDesk.Schema,
        AgentConfirmation.Never,
        "Other dates or guests for a stay that has not begun: whether they are free, the price before and after with the tourist tax, the rules of the house, the cleaning, the guests who arrive "
        + "on the day of the departure, until when an offer would hold. With the booking alone it says whether the stay can be changed and which offer or request is open. Changes nothing.")
    {
        Gives = "{bookingId, propertyId, channel, stay: {arrival, departure, nights, adults, children}, canOffer, why?, asked?: {arrival, departure, nights}, price?: {before, after, difference, currency}, othersArriveOnDeparture?}",
        Prepares = new AgentToolPreparation(StayOfferChangeTool.Name, StayToolCodes.Possible),
    };

    protected override async Task<AgentToolResult> ExecuteAsync(StayChangeInput input, AgentToolCall call, CancellationToken ct) =>
        await desk.LookAsync(call.OrgId, input, ct) is not { } look
            ? Refused(StayToolCodes.BookingNotFound)
            : Done(StayChangeDesk.Describe(look), look.Refusal ?? (look.Pending is not null ? StayToolCodes.RequestPending : look.Quote is null ? StayToolCodes.Changeable : StayToolCodes.Possible));
}

public sealed class StayOfferChangeTool(StayChangeDesk desk, IGuestStayOffers offers, IGuestConversationDesk conversations, AgentToolReach reach, TimeProvider clock) : AgentTool<StayChangeInput>
{
    public const string Name = "stays.offer_change";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "booking.write", FeatureFlags.GuestPortal, StayChangeDesk.Schema,
        AgentConfirmation.Never,
        "Offers the guest other dates at the price CasaZen works out, by e-mail and in the guest portal. The offer ends after 24 hours, or before the arrival. The stay changes only when the guest "
        + "accepts. The price cannot be chosen: when the person named one, say so. A lower price, a refund or a broken rule of the house asks the person first.");

    protected override async Task<AgentToolResult> ExecuteAsync(StayChangeInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.LookAsync(call.OrgId, input, ct) is not { } look)
            return Refused(StayToolCodes.BookingNotFound);

        var offerId = OfferIdOf(call);
        if (look.Offer is { } last && last.Id == offerId)
        {
            // The same call, asked again because its end was not known: the offer is there, the guest is told again.
            return call.DryRun || last.State != GuestStayOfferState.Open || look.Wish is null || look.Quote is null
                ? Offered(last, look)
                : Offered(await offers.MakeAsync(look.Booking, look.Wish, look.Quote, offerId, call.UserId, ct), look);
        }

        if (look.Refusal is { } refusal || look.Quote is null || look.Wish is null)
            return Refused(look.Refusal ?? StayToolCodes.NoChange, StayChangeDesk.Describe(look));
        if (look.Pending is not null)
            return Refused(StayToolCodes.RequestPending, StayChangeDesk.Describe(look));
        if (look.Offer is { } known && known.IsFor(look.Wish))
        {
            if (known.State is GuestStayOfferState.Open or GuestStayOfferState.WaitsForHost)
                return Refused(StayToolCodes.AlreadyOffered, StayChangeDesk.Describe(look));
            if (known.State == GuestStayOfferState.Declined && call.RunId is not null)
                return Refused(StayToolCodes.AlreadyDeclined, StayChangeDesk.Describe(look));
        }

        if (!await offers.CanReachAsync(look.Booking, ct))
            return Refused(StayToolCodes.NoChannel);

        var houses = await reach.OfAsync(call, ct);
        if (call.RunId is not null && await conversations.ReadAsync(houses.Host, look.Booking.Id, ct) is { } conversation && conversation.IsHeldByPerson(clock.GetUtcNow().UtcDateTime))
            return Refused(GuestToolCodes.PersonAnswers);

        var confirmation = new AgentConfirmationRequest(QuestionOf(look), look.MoneyLost, look.Quote.Currency, StayChangeDesk.Facts(look), look.OfferUntilUtc);
        if (call.DryRun)
        {
            return new AgentToolResult(
                confirmation.Code == Name ? AgentStepOutcome.Ok : AgentStepOutcome.NeedsConfirmation, StayToolCodes.Offered, Confirmation: confirmation);
        }

        return Offered(await offers.MakeAsync(look.Booking, look.Wish, look.Quote, offerId, call.UserId, ct), look) with { Confirmation = confirmation };
    }

    /// <summary>The offer of a call is always the same one: a call made twice never leaves two offers.</summary>
    internal static Guid OfferIdOf(AgentToolCall call) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{call.OrgId:N}:{call.IdempotencyKey}")).AsSpan(0, 16));

    // Money that goes back or does not come in is always for a person, whatever the limit of the flow. So is a stay the rules of the house would not sell.
    private static string QuestionOf(StayChangeLook look) =>
        look.Refund is not null ? StayToolCodes.Refund
        : look.Quote!.NewTotal < look.Quote.PreviousTotal ? StayToolCodes.LowerPrice
        : look.Rule is not null ? StayToolCodes.OutsideRules
        : look.Turnover is { IsNew: true } ? StayToolCodes.SameDayArrival
        : Name;

    private static AgentToolResult Offered(GuestStayOffer offer, StayChangeLook look) =>
        Done(new
        {
            offerId = offer.Id,
            state = offer.State,
            arrival = offer.Terms.Arrival,
            departure = offer.Terms.Departure,
            total = offer.Terms.NewTotal,
            currency = offer.Terms.Currency,
            until = HouseTime.Of(offer.Terms.ExpiresAt, look.Booking.Property.Timezone),
        }, StayToolCodes.Offered) with
        { Evidence = StayChangeDesk.Evidence(look.Booking.Id) };
}

public sealed class StaySayNotPossibleTool(
    StayChangeDesk desk, AgentCaseLog log, IGuestConversationDesk conversations, IMessageReplyService messages, AgentToolReach reach, TimeProvider clock,
    IGuestEmailLanguageProvider? languages = null) : AgentTool<StayChangeInput>
{
    public const string Name = "stays.say_not_possible";

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "booking.write", null, StayChangeDesk.Schema,
        AgentConfirmation.Never,
        "Tells the guest that the other dates they asked for are not possible: taken, too close to the arrival, to be asked on the portal of the booking, or refused by the host. CasaZen writes the "
        + "message in the language of the guest. Refused when the dates can be offered.");

    protected override async Task<AgentToolResult> ExecuteAsync(StayChangeInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await desk.LookAsync(call.OrgId, input, ct) is not { } look)
            return Refused(StayToolCodes.BookingNotFound);
        if (look.Wish is not { } wish)
            return Refused(StayToolCodes.NoChange);

        var history = await log.ReadAsync(call.OrgId, look.Booking.Id, call.RunId, null, ct);
        if (ReasonOf(look, history) is not { } reason)
            return Refused(look.Refusal ?? StayToolCodes.IsPossible, StayChangeDesk.Describe(look));

        var notice = $"{reason}:{wish.Arrival:yyyyMMdd}-{wish.Departure:yyyyMMdd}";
        if (history.WasTold(Name, notice))
            return Refused(StayToolCodes.AlreadyTold);

        var houses = await reach.OfAsync(call, ct);
        var conversation = await conversations.ReadAsync(houses.Host, look.Booking.Id, ct);
        if (call.RunId is not null && conversation?.IsHeldByPerson(clock.GetUtcNow().UtcDateTime) == true)
            return Refused(GuestToolCodes.PersonAnswers);

        // Who has just written is answered there, also when nobody could open a conversation with them first: the guest of a portal who writes in the page of the stay, for one.
        var waiting = conversation is { Unanswered.Count: > 0 };
        if (!waiting && (await messages.ChooseChannelAsync(houses.Host, look.Booking.Id, ct)).Channel == MessageContactChannel.None)
            return Refused(StayToolCodes.NoChannel);

        var facts = StayChangeDesk.Facts(look);
        var confirmation = new AgentConfirmationRequest(Name, null, null, facts, null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, StayToolCodes.Told, Confirmation: confirmation);

        var culture = await languages.CultureOrAsync(call.OrgId, look.Booking.Id, EmailTemplates.DefaultCulture, cancellationToken: ct);
        var text = GuestStayTexts.NotPossible(reason, DateOnly.FromDateTime(look.Booking.CheckInDate), DateOnly.FromDateTime(look.Booking.CheckOutDate), culture);
        if (waiting)
        {
            var outcome = await conversations.AnswerAsync(houses.Host, conversation!, text, ct);
            if (outcome != GuestAnswerOutcome.Sent)
                return Refused(outcome switch
                {
                    GuestAnswerOutcome.AlreadyAnswered => GuestToolCodes.AlreadyAnswered,
                    GuestAnswerOutcome.Unconfirmed => GuestToolCodes.ReplyUnconfirmed,
                    _ => GuestToolCodes.ReplyNotSent,
                });
        }
        else
        {
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(call.IdempotencyKey)));
            await messages.StartConversationAsync(houses.Host, look.Booking.Id, text, key, userId: null, MessageOrigin.Assistant, ct);
        }

        return Done(new { notice }, StayToolCodes.Told) with { Confirmation = confirmation, Evidence = StayChangeDesk.Evidence(look.Booking.Id) };
    }

    // «The host said no» is told only after somebody of the organization has refused that offer.
    private static StayRefusal? ReasonOf(StayChangeLook look, AgentCaseHistory history) => look.Refusal switch
    {
        StayToolCodes.Taken => StayRefusal.Taken,
        StayToolCodes.TooLate => StayRefusal.TooLate,
        StayToolCodes.ByPortal => StayRefusal.Channel,
        null when history.RefusedTools.Contains(StayOfferChangeTool.Name) => StayRefusal.Refused,
        _ => null,
    };
}
