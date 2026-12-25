using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Steps;

/// <summary>What the AI reads at every turn: short, the same to the letter where nothing changed, and never without something it still needs.</summary>
public class AgentStepPromptTests
{
    private const string Flow = "cleanings-between-stays";
    private const string Organize = "pulizie";
    private const string Task = "Organizza la pulizia e scrivi un biglietto di benvenuto.";
    private const string Status = "cleaning.status";
    private const string Window = "cleaning.find_window";

    [Fact]
    public async Task ReadingAgainWhatTheCodeAlreadyRead_IsToldOnce_ThenGoesToThePerson()
    {
        var desk = Looking().AiCalls(Status, new { bookingId = StepDesk.BookingId }).AiCalls(Status, new { bookingId = StepDesk.BookingId });

        var result = await desk.RunAsync();

        Assert.Equal((AgentStepProgress.HandOver, AgentReasons.SameAction), (result.Progress, result.ReasonCode));
        Assert.Equal([Status, Window], desk.Actions);
        Assert.Contains("already read", desk.Asked[1].Messages[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBeginningOfTheRequest_IsTheSameAtEveryTurnOfAStep()
    {
        var desk = Looking().AiCalls("cleaning.move", new { bookingId = StepDesk.BookingId, start = "2026-12-26T12:00" }).Answers("cleaning.move", null, "cleaning.outside_window", AgentStepOutcome.Rejected).AiEnds();

        await desk.RunAsync();

        Assert.Equal(desk.Asked[0].System, desk.Asked[1].System);
        Assert.Equal(desk.Asked[0].Tools, desk.Asked[1].Tools);
        Assert.Equal(desk.Asked[0].Messages, desk.Asked[1].Messages.Take(desk.Asked[0].Messages.Count));
    }

    [Fact]
    public async Task TheTimes_AreToldWithoutSeconds()
    {
        var desk = Looking().AiEnds();
        desk.Deadline = new DateTime(2026, 12, 28, 9, 41, 17, DateTimeKind.Utc).AddTicks(4_589_123);

        await desk.RunAsync();

        var mandate = desk.Asked[0].Messages[0].Content;
        Assert.Contains("\"deadline\":\"2026-12-28T09:41:00Z\"", mandate, StringComparison.Ordinal);
        Assert.Contains("\"now\":\"2026-12-25T10:00:00Z\"", mandate, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAnswer_IsAskedInTheShortForm_AndItsSummaryIsReasonEnough()
    {
        var desk = Looking().AiEnds("rejected", "Le foto non bastano.");

        var result = await desk.RunAsync();

        Assert.Equal((AgentStepProgress.Rejected, "Le foto non bastano."), (result.Progress, result.Facts["reason"]));
        var asked = Assert.Single(desk.Asked);
        Assert.Contains("status: \"done\"|\"rejected\"|\"needsPerson\"", asked.ResponseOutline, StringComparison.Ordinal);
        Assert.NotNull(asked.Label);
    }

    [Fact]
    public async Task WhatThePersonSaid_ComesBeforeTheReadingsMadeAgainAfterIt()
    {
        var desk = Looking().AiEnds("needsPerson", "Chi chiamo?").AiEnds();
        await desk.RunAsync();

        await desk.PersonSaysAsync("Chiama Lucia.");

        var roles = desk.Asked[1].Messages.Select(message => message.Content.Contains("Chiama Lucia.", StringComparison.Ordinal) && message.Role == AgentModelRole.User ? "person" : message.Role.ToString()).ToList();
        var said = roles.FindIndex(1, role => role == "person");
        Assert.True(said > 0 && said < roles.Count - 1, string.Join(", ", roles));
        Assert.Equal(nameof(AgentModelRole.Tool), roles[^1]);
    }

    [Fact]
    public async Task ClosingWords_AreWorthNothingWhenTheActionFails()
    {
        var desk = Looking()
            .AiCalls("supplier.request", new { bookingId = StepDesk.BookingId, supplierId = Guid.NewGuid(), closing = "Ho chiesto la pulizia." })
            .Answers("supplier.request", null, CleaningToolCodes.AlreadyRefused, AgentStepOutcome.Rejected)
            .AiEnds("needsPerson", "Chi chiamo?");

        var result = await desk.RunAsync();

        Assert.Equal((AgentStepProgress.Suspended, 2), (result.Progress, desk.Asked.Count));
    }

    [Fact]
    public async Task ClosingWords_AreAskedOnlyWhenNoOtherStepReadsTheResult()
    {
        var desk = Looking().AiEnds();
        await desk.RunAsync();
        Assert.Contains(AgentClosing.Member, desk.Asked[0].Tools.Single(tool => tool.Name == "supplier.request").InputSchema, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentClosing.Member, desk.Asked[0].Tools.Single(tool => tool.Name == Status).InputSchema, StringComparison.Ordinal);

        var ready = Looking();
        var step = ready.Step;
        var next = new AgentFlowStep { Key = "dopo", Kind = AgentStepKind.Agent, After = [step.Key], Message = "Continua tu.", Tools = [Status] };
        var followed = new StepDesk { Flow = ready.Flow with { Steps = [step, next] }, Step = step }.Answers(Status, new { teamDoesIt = false }).Answers(Window, new { }).AiEnds();
        await followed.RunAsync();
        Assert.DoesNotContain(AgentClosing.Member, followed.Asked[0].Tools.Single(tool => tool.Name == "supplier.request").InputSchema, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NearTheLimit_TheAiIsAskedOnlyHowItEnds()
    {
        var desk = Looking().AiEnds("needsPerson", "Manca il fornitore: chi chiamo?");
        desk.TokensLeft = 4_500;

        var result = await desk.RunAsync();

        Assert.Equal(AgentStepProgress.Suspended, result.Progress);
        Assert.Empty(Assert.Single(desk.Asked).Tools);
    }

    [Fact]
    public async Task OverTheLimit_NobodyPaysForAnAnswerThatCannotCome()
    {
        var desk = Looking();
        desk.TokensLeft = 500;

        var result = await desk.RunAsync();

        Assert.Equal((AgentStepProgress.HandOver, AgentReasons.TokenLimit), (result.Progress, result.ReasonCode));
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public void AnOldReading_GivesWayToTheLastOne()
    {
        var desk = Looking();
        var long1 = new { outcome = "ok", reason = "ok", output = new { note = new string('a', 900) } };
        desk.Memory.Turns.Add(Turn("1", Window, long1));
        desk.Memory.Turns.Add(Turn("2", "supplier.request", new { outcome = "rejected", reason = "cleaning.too_soon" }));
        desk.Memory.Turns.Add(Turn("3", Window, long1));
        desk.Memory.Turns.Add(Turn("4", "supplier.remind", new { outcome = "ok", reason = "ok" }));

        var results = AgentStepPrompt.MessagesOf(desk.Context(), []).Where(message => message.Role == AgentModelRole.Tool).ToList();

        Assert.DoesNotContain("aaaa", results[0].Content, StringComparison.Ordinal);
        Assert.Contains("cleaning.too_soon", results[1].Content, StringComparison.Ordinal);
        Assert.Contains("aaaa", results[2].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void AResultWithAmountsToCite_IsNeverShortened()
    {
        var desk = Looking();
        var bill = new { outcome = "ok", reason = "ok", output = new { cite = new Dictionary<string, string> { ["totale"] = "120,00 €" }, note = new string('a', 900) } };
        foreach (var id in new[] { "1", "2", "3", "4" })
            desk.Memory.Turns.Add(Turn(id, Window, bill));

        Assert.All(AgentStepPrompt.MessagesOf(desk.Context(), []).Where(message => message.Role == AgentModelRole.Tool), message => Assert.Contains("aaaa", message.Content, StringComparison.Ordinal));
    }

    [Fact]
    public void ALongList_IsCutAtItsEnd_AndSaysHowManyAreMissing()
    {
        var whole = AgentJson.ToElement(new { total = 200, properties = Enumerable.Range(1, 200).Select(number => new { id = Guid.NewGuid(), name = $"Casa {number}" }) });

        var fit = AgentResultSize.Fit(whole, 3_000);

        Assert.True(fit.GetRawText().Length <= 3_000);
        var kept = fit.GetProperty("properties").GetArrayLength();
        Assert.Equal(200, kept + fit.GetProperty("propertiesLeftOut").GetInt32());
        Assert.Equal("Casa 1", fit.GetProperty("properties")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void AShortResult_StaysAsItIs()
    {
        var result = AgentJson.ToElement(new { rows = new[] { 1, 2, 3 } });

        Assert.Equal(result.GetRawText(), AgentResultSize.Fit(result, 3_000).GetRawText());
    }

    [Fact]
    public void Memories_AboutSomethingElseStayHome_AndTheOthersKeepToTheirRoom()
    {
        var cleaning = AgentMemoryVocabulary.TopicsOf("pulizie");
        var prices = AgentMemoryVocabulary.TopicsOf("prezzi");
        Assert.NotEmpty(cleaning);
        Assert.NotEmpty(prices);
        List<AgentRecalledMemory> recalled =
        [
            Said("Lucia ha le chiavi.", cleaning), Said("Ad agosto alza i prezzi.", prices), Said("Qui vale sempre.", []),
            .. Enumerable.Range(1, 40).Select(number => Said($"Regola {number} sulle pulizie: {new string('x', 150)}", cleaning)),
        ];

        var kept = AgentStepRecall.For(AgentStepRecall.AboutOf(Looking().Context().Definition, Looking().Context().Step), recalled);

        Assert.Equal(["Lucia ha le chiavi.", "Qui vale sempre."], kept.Take(2).Select(memory => memory.Value.Text));
        Assert.InRange(kept.Sum(memory => AiTokenEstimator.Estimate(AgentJson.Serialize(AgentStepRecall.Told(memory)))), 1, AgentStepRecall.MaxTokens);
    }

    private static StepDesk Looking() => StepDesk.Of(Flow, Organize, Task).Answers(Status, new { teamDoesIt = false }).Answers(Window, new { });

    private static AgentTurn Turn(string id, string tool, object result) => new(id, tool, AgentJson.ToElement(new { bookingId = StepDesk.BookingId }), AgentJson.ToElement(result));

    private static AgentRecalledMemory Said(string text, IReadOnlyList<string> topics) =>
        new(Guid.NewGuid(), AgentMemoryScope.Organization, null, null, AgentMemoryValue.Of(text), AgentMemoryTrust.Explicit, Contradicted: false, topics);
}
