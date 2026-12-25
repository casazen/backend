using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Steps;

/// <summary>One more night: the AI reads what the guest wrote, once and with no tools. What follows from its closed answer is a rule.</summary>
public class StayPilotTests
{
    private const string Flow = "one-more-night";
    private const string Read = "leggi";
    private const string Offer = "offerta";

    [Fact]
    public async Task ARequestToStayLonger_GoesOnWithItsNights_WithoutAskingTheAgent()
    {
        var desk = StepDesk.Of(Flow, Read).Answers(GuestReadMessageTool.Name, new { request = "extend", nights = 1, personNeeded = false });

        var result = await desk.RunAsync();

        Assert.Equal(AgentStepProgress.Completed, result.Progress);
        Assert.Equal(("extend", 1), (result.Output!.Value.GetProperty("output").GetProperty("request").GetString(), result.Output.Value.GetProperty("output").GetProperty("nights").GetInt32()));
        Assert.Empty(desk.Asked);
    }

    [Theory]
    [InlineData("question", false, AgentStepProgress.Rejected)]
    [InlineData("thanks", false, AgentStepProgress.Rejected)]
    [InlineData("extend", true, AgentStepProgress.Suspended)]
    public async Task AnyOtherMessage_EndsHereOrGoesToThePerson(string request, bool personNeeded, AgentStepProgress expected)
    {
        var desk = StepDesk.Of(Flow, Read).Answers(GuestReadMessageTool.Name, new { request, personNeeded });

        Assert.Equal(expected, (await desk.RunAsync()).Progress);
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task FreeDates_AreOfferedAndThePriceIsLeftToCasaZen()
    {
        var desk = Offering(new { request = "extend", nights = 1 })
            .Answers(StayCheckChangeTool.Name, new { canOffer = true })
            .Answers(StayOfferChangeTool.Name, new { });

        Assert.Equal(AgentStepProgress.Completed, (await desk.RunAsync()).Progress);
        Assert.Equal([StayCheckChangeTool.Name, StayOfferChangeTool.Name], desk.Actions);
        Assert.Equal(1, desk.Done[^1].Input.GetProperty("addNights").GetInt32());
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public async Task TakenDates_AreSaidToTheGuest()
    {
        var desk = Offering(new { request = "shorten", nights = 2 })
            .Answers(StayCheckChangeTool.Name, new { canOffer = false, why = StayToolCodes.Taken })
            .Answers(StaySayNotPossibleTool.Name, new { });

        Assert.Equal(AgentStepProgress.Completed, (await desk.RunAsync()).Progress);
        Assert.Equal([StayCheckChangeTool.Name, StaySayNotPossibleTool.Name], desk.Actions);
        Assert.Equal(-2, desk.Done[^1].Input.GetProperty("addNights").GetInt32());
    }

    [Fact]
    public async Task ARequestWithoutDates_AsksThePersonInsteadOfGuessing()
    {
        var desk = Offering(new { request = "move" });

        var result = await desk.RunAsync();

        Assert.Equal((AgentStepProgress.Suspended, AgentReasons.AiAsksPerson), (result.Progress, result.ReasonCode));
        Assert.Empty(desk.Done);
    }

    [Fact]
    public async Task ThePersonAnswers_AndTheAiTakesItFromThere()
    {
        var desk = Offering(new { request = "move" })
            .AiCalls(StayCheckChangeTool.Name, new { bookingId = StepDesk.BookingId, arrival = "2027-01-02", departure = "2027-01-04" })
            .Answers(StayCheckChangeTool.Name, new { canOffer = false, why = StayToolCodes.TooLate })
            .AiCalls(StaySayNotPossibleTool.Name, new { bookingId = StepDesk.BookingId, arrival = "2027-01-02", departure = "2027-01-04", closing = "Ho detto all'ospite che non si può." })
            .Answers(StaySayNotPossibleTool.Name, new { });
        await desk.RunAsync();

        var result = await desk.PersonSaysAsync("Dal 2 al 4 gennaio");

        Assert.Equal(AgentStepProgress.Completed, result.Progress);
        Assert.Contains("Dal 2 al 4 gennaio", desk.Asked[0].Messages[^1].Content, StringComparison.Ordinal);
        Assert.Equal(2, desk.Asked.Count);
    }

    private static StepDesk Offering(object asked)
    {
        var desk = StepDesk.Of(Flow, Offer);
        desk.Before[Read] = AgentJson.ToElement(new { summary = "L’ospite chiede di cambiare il soggiorno.", output = asked });
        return desk;
    }
}
