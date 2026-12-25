using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Infrastructure.Agents.Services.Updates;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentTrialComparisonTests
{
    private static readonly AgentSubject Booking = new(AgentSubjectTypes.Booking, Guid.NewGuid());

    private static readonly Dictionary<string, string> Renamed = new() { ["supplier.request"] = "supplier.ask" };

    private static readonly HashSet<string> Defaults = ["EUR"];

    [Fact]
    public void Problems_AreAnErrorThatWasNotThereAndAQuestionThatIsGone()
    {
        var fine = Trial(AgentTrialOutcome.Ok, AgentReasons.StepsDone);
        var broken = Trial(AgentTrialOutcome.Fail, AgentReasons.ToolInputInvalid);
        var asks = Trial(AgentTrialOutcome.Ask, AgentReasons.ToolAmountOverLimit);

        Assert.Empty(AgentTrialComparison.Problems(fine, fine));
        Assert.Empty(AgentTrialComparison.Problems(null, fine));
        Assert.Empty(AgentTrialComparison.Problems(broken, broken));
        Assert.Empty(AgentTrialComparison.Problems(broken, fine));
        Assert.Empty(AgentTrialComparison.Problems(fine, asks));
        Assert.Equal([$"case:{AgentReasons.ToolInputInvalid}"], AgentTrialComparison.Problems(null, broken));
        Assert.Equal([$"case:{AgentReasons.ToolInputInvalid}"], AgentTrialComparison.Problems(fine, broken));
        Assert.Equal([$"question:{AgentReasons.ToolAmountOverLimit}"], AgentTrialComparison.Problems(asks, fine));
    }

    [Fact]
    public void Differences_OfTheSameWorkWithAnotherName_AreNone()
    {
        var before = Write("supplier.request", new { who = "Bianchi", amount = 20 }, 20);

        Assert.Empty(Compare(before, Write("supplier.ask", new { supplier = "Bianchi", amount = 20 }, 20)));
        Assert.Empty(Compare(before, Write("supplier.ask", new { supplier = "Bianchi", amount = 20, currency = "EUR" }, 20)));
    }

    [Fact]
    public void Differences_FindAnotherFunctionAmountPersonOrValue()
    {
        var before = Write("supplier.request", new { who = "Bianchi", amount = 20 }, 20, ("who", "Bianchi"));

        Assert.Equal(["writes"], Compare(before));
        Assert.Equal(["writes"], Compare(before, before with { Tool = "supplier.ask" }, before with { Tool = "supplier.ask" }));
        Assert.Equal(["tool"], Compare(before, before with { Tool = "messages.draft" }));
        Assert.Equal(["amount"], Compare(before, Write("supplier.ask", new { who = "Bianchi", amount = 20 }, 25, ("who", "Bianchi"))));
        Assert.Equal(["facts"], Compare(before, Write("supplier.ask", new { who = "Bianchi", amount = 20 }, 20, ("who", "Verdi"))));
        Assert.Equal(["values"], Compare(before, Write("supplier.ask", new { who = "Bianchi" }, 20, ("who", "Bianchi"))));
        Assert.Equal(["values"], Compare(before, Write("supplier.ask", new { who = "Bianchi", amount = 20, urgent = true }, 20, ("who", "Bianchi"))));
    }

    [Fact]
    public void Unproved_IsTheCodeThatNeverRanOrGaveSomethingElseBack()
    {
        var trial = Trial(AgentTrialOutcome.Ok, AgentReasons.StepsDone);
        var old = trial with { Runs = [new AgentTrialRun(Booking.Id, "conti", AgentJson.ToElement(new { a = 1, b = 2 }))] };

        Assert.Empty(AgentTrialComparison.Unproved(old, trial with { Runs = [new AgentTrialRun(Booking.Id, "conti", AgentJson.ToElement(new { b = 2, a = 1 }))] }, ["conti"]));
        Assert.Equal(["output:conti"], AgentTrialComparison.Unproved(old, trial with { Runs = [new AgentTrialRun(Booking.Id, "conti", AgentJson.ToElement(new { a = 1 }))] }, ["conti"]));
        Assert.Equal(["output:conti"], AgentTrialComparison.Unproved(null, old, ["conti"]));
        Assert.Equal(["not_run:conti"], AgentTrialComparison.Unproved(old, trial, ["conti"]));
        Assert.Empty(AgentTrialComparison.Unproved(null, trial, []));
    }

    [Fact]
    public void Constants_AreEveryNumberAndWordOfTheCode() =>
        Assert.Equal(
            ["20", "Bianchi", "Ciao ", "true"],
            AgentScriptConstants.Of("const who = 'Bianchi'; if (true) { return { who, amount: 20, text: `Ciao ${who}` }; }").Order(StringComparer.Ordinal));

    private static IReadOnlyList<string> Compare(AgentTrialWrite before, params AgentTrialWrite[] after)
    {
        var trial = Trial(AgentTrialOutcome.Ok, AgentReasons.StepsDone);
        return AgentTrialComparison.Differences(trial with { Writes = [before] }, trial with { Writes = after }, Renamed, Defaults);
    }

    private static AgentTrialEvidence Trial(AgentTrialOutcome outcome, string code) =>
        new(new AgentTrial([new AgentTrialCase(Booking, null, outcome, code, new Dictionary<string, string>(), null)]), [], []);

    private static AgentTrialWrite Write(string tool, object input, decimal amount, params (string Name, string Value)[] facts) =>
        new(Booking.Id, "conti", tool, AgentJson.ToElement(input), new AgentConfirmationRequest(tool, amount, "EUR", facts.ToDictionary(fact => fact.Name, fact => fact.Value), null));
}
