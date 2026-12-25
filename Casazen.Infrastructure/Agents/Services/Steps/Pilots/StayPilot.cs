using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Messages.Services;
using static Casazen.Infrastructure.Agents.Services.Steps.Pilots.AgentPilotMove;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

/// <summary>
/// What a guest wrote and the change of dates that follows. The message is read by the AI once, without tools; what to do with its closed answer (a kind of request, nights, dates) is a rule.
/// </summary>
internal static class StayPilot
{
    public static AgentPilotMove? NextOf(AgentPilotCase given)
    {
        if (given.BookingId is not { } bookingId)
            return null;
        if (given is { RulesAreEnough: true, Language: { } language } && given.Has(StayOfferChangeTool.Name))
            return Change(given, bookingId, key => AgentPilotTexts.Get(key, language), language);

        // A flow that starts from a message always begins by reading it.
        if (!given.Has(GuestReadMessageTool.Name) || !given.StartsWith(GuestConversationDesk.MessageReceived))
            return null;
        if (given.Last is not { } last)
            return Do(GuestReadMessageTool.Name, new { bookingId });
        if (given is { RulesAreEnough: true, Language: { } known } && !given.Has(GuestReplyTool.Name))
            return Understood(last, key => AgentPilotTexts.Get(key, known));
        return last switch
        {
            { Tool: GuestReadMessageTool.Name, Reason: GuestToolCodes.NoMessage } when given.Turns.Count == 1 && given.Has(GuestReplyTool.Name) => Done(AgentPilotTexts.Get("StayNothingToRead", given.Language)),
            { Tool: GuestReadMessageTool.Name, Ok: true, Output: var read } when read.TextAt("request") == "question" && !read.IsTrueAt("personNeeded") && given.Has(GuestHouseInfoTool.Name) =>
                Do(GuestHouseInfoTool.Name, new { bookingId }),
            _ => null,
        };
    }

    private static AgentPilotMove? Understood(AgentPilotTurn last, Func<string, string> say) => last switch
    {
        { Tool: not GuestReadMessageTool.Name } => null,
        { Reason: GuestToolCodes.NoMessage } => Rejected(say("StayNothingToRead")),
        { Ok: false } => Ask(say("StayUnclear")),
        { Output: var read } when !IsChange(read) => Rejected(say("StayNoChange")),
        { Output: var read } when read.IsTrueAt("personNeeded") => Ask(say("StayPersonNeeded")),
        { Output: var read } => Done(say("StayChangeAsked"), new
        {
            request = read.TextAt("request"),
            nights = read.At("nights"),
            arrival = read.At("arrival"),
            departure = read.At("departure"),
            adults = read.At("adults"),
            children = read.At("children"),
        }),
    };

    private static bool IsChange(JsonElement? read) => read.TextAt("request") is "extend" or "shorten" or "move" or "guests";

    private static AgentPilotMove? Change(AgentPilotCase given, Guid bookingId, Func<string, string> say, string language)
    {
        if (!given.Has(StayCheckChangeTool.Name) || !given.Has(StaySayNotPossibleTool.Name) || Asked(given) is not { } asked)
            return null;
        if (WishOf(asked, bookingId) is not { } wish)
            return Ask(say("StayWhichDates"));
        if (given.Last is { Tool: StayOfferChangeTool.Name, Reason: AgentReasons.ConfirmRejected })
            return Do(StaySayNotPossibleTool.Name, wish);

        var look = Do(StayCheckChangeTool.Name, wish);
        if (given.Last is not { } last || (given.CalledBack && !given.IsFresh(look)))
            return look;

        switch (last)
        {
            case { Tool: StayCheckChangeTool.Name, Output: var seen } when seen.IsTrueAt("canOffer"):
                return Do(StayOfferChangeTool.Name, wish);
            case { Tool: StayOfferChangeTool.Name, Ok: true }:
                return Done(say("StayOffered"));
            case { Tool: StaySayNotPossibleTool.Name, Ok: true }:
                return Done(say("StayTold"));
        }

        return (last.Output.TextAt("why") ?? last.Reason) switch
        {
            StayToolCodes.Taken or StayToolCodes.TooLate or StayToolCodes.ByPortal when last.Tool != StaySayNotPossibleTool.Name => Do(StaySayNotPossibleTool.Name, wish),
            StayToolCodes.AlreadyOffered or StayToolCodes.AlreadyDeclined or StayToolCodes.Started or StayToolCodes.AlreadyTold or GuestToolCodes.PersonAnswers => Done(say("StayNothingElse")),
            StayToolCodes.AgesNeeded => Ask(say("StayAges")),
            var why => Ask(AgentPilotTexts.WithReason("StayAskHost", why, language)),
        };
    }

    // What the step before understood: when it is not there, only the AI can find out.
    private static JsonElement? Asked(AgentPilotCase given) =>
        given.Before.TryGetValue(OneMoreNight.ReadStep, out var before) && before.At("output") is { ValueKind: JsonValueKind.Object } asked && IsChange(asked) ? asked : null;

    private static object? WishOf(JsonElement? asked, Guid bookingId)
    {
        var (nights, arrival, departure, adults) = (asked.NumberAt("nights"), asked.TextAt("arrival"), asked.TextAt("departure"), asked.NumberAt("adults"));
        return nights is null && arrival is null && departure is null && adults is null
            ? null
            : new { bookingId, addNights = departure is not null ? null : asked.TextAt("request") == "shorten" ? -nights : nights, arrival, departure, adults };
    }
}
