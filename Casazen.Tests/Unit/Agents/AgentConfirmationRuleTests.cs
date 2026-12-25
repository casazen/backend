using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentConfirmationRuleTests
{
    private static AgentToolDescriptor Tool(AgentToolEffect effect, AgentConfirmation confirmation) => new("test.tool", 1, effect, "property.read", null, "{}", confirmation, "Test");

    private static AgentToolResult Preview(decimal? amount = null, string? currency = "EUR", string code = "") =>
        new(AgentStepOutcome.Ok, "step.done", null, new AgentConfirmationRequest(code, amount, currency, new Dictionary<string, string>(), null));

    private static AgentExecutionLimits Limits(AgentAutonomy autonomy = AgentAutonomy.WithinLimits, decimal? max = 60) => new(12, 60_000, max, "EUR", autonomy, ["test.tool"], null);

    [Theory]
    [InlineData(AgentAutonomy.WithinLimits, 60, null)]
    [InlineData(AgentAutonomy.WithinLimits, 60.01, AgentReasons.ToolAmountOverLimit)]
    [InlineData(AgentAutonomy.TestOnly, 60, null)]
    [InlineData(AgentAutonomy.TestOnly, 90, AgentReasons.ToolAmountOverLimit)]
    [InlineData(AgentAutonomy.Ask, 10, AgentReasons.ToolNeedsConfirmation)]
    [InlineData(AgentAutonomy.Ask, 90, AgentReasons.ToolAmountOverLimit)]
    public void AnAmount_AsksOverTheLimitOrWhenTheFlowAsksAlways(AgentAutonomy autonomy, double amount, string? expected) =>
        Assert.Equal(expected, AgentConfirmationRule.Of(Tool(AgentToolEffect.ExternalSend, AgentConfirmation.OverLimit), Preview((decimal)amount), Limits(autonomy), askedByFlow: false));

    [Fact]
    public void AnAmount_WithNoLimitOrInAnotherCurrency_Asks()
    {
        var tool = Tool(AgentToolEffect.ExternalSend, AgentConfirmation.OverLimit);

        Assert.Equal(AgentReasons.ToolAmountOverLimit, AgentConfirmationRule.Of(tool, Preview(1), Limits(max: null), askedByFlow: false));
        Assert.Equal(AgentReasons.ToolAmountOverLimit, AgentConfirmationRule.Of(tool, Preview(1, "CHF"), Limits(), askedByFlow: false));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(90)]
    public void AToolThatAsksByItself_KeepsItsQuestionOverTheLimitToo(double amount) => Assert.Equal(
        "supplier.charges_card",
        AgentConfirmationRule.Of(
            Tool(AgentToolEffect.ExternalSend, AgentConfirmation.OverLimit), Preview((decimal)amount, code: "supplier.charges_card") with { Outcome = AgentStepOutcome.NeedsConfirmation }, Limits(), askedByFlow: false));

    [Fact]
    public void WhoHasNoLimit_IsNeverOverIt() => Assert.False(AgentConfirmationRule.IsOver(1_000_000, "CHF", Limits(max: AgentExecutionLimits.Unlimited)));

    public static TheoryData<string, AgentGivenYes, bool> Yeses => new()
    {
        { "the same question", Yes(), true },
        { "a lower amount than the one of the yes", Yes(amount: 70), true },
        { "a higher amount than the one of the yes", Yes(amount: 50), false },
        { "a yes without an amount", Yes() with { Amount = null }, false },
        { "another currency", Yes() with { Currency = "CHF" }, false },
        { "another question", Yes() with { Code = "stays.lower_price" }, false },
        { "a yes that does not say its question", Yes() with { Code = null }, false },
        { "another value", Yes(to: "13/07"), false },
        { "a value that was not shown", Yes() with { Facts = new Dictionary<string, string> { ["amount"] = "60 €" } }, false },
        { "a value that is not there any more", Yes() with { Facts = new Dictionary<string, string> { ["to"] = "12/07", ["house"] = "Casa Prova" } }, false },
    };

    [Theory]
    [MemberData(nameof(Yeses))]
    public void AYes_IsWorthForTheQuestionItAnswered(string what, AgentGivenYes yes, bool expected)
    {
        var now = new AgentConfirmationRequest("stays.refund", 60, "EUR", new Dictionary<string, string> { ["to"] = "12/07" }, null);

        Assert.True(expected == AgentConfirmationRule.Covers(yes, "stays.refund", now, Limits()), what);
    }

    private static AgentGivenYes Yes(decimal amount = 60, string to = "12/07") =>
        new("stays.refund", amount, "EUR", new Dictionary<string, string> { ["to"] = to, ["amount"] = $"{amount} €", ["limit"] = "50 €" });

    [Theory]
    [InlineData(AgentToolEffect.SensitiveWrite, AgentConfirmation.Never)]
    [InlineData(AgentToolEffect.ReversibleWrite, AgentConfirmation.Always)]
    public void WhatCannotBeTakenBack_AsksWhateverTheAutonomy(AgentToolEffect effect, AgentConfirmation confirmation) =>
        Assert.Equal(AgentReasons.ToolNeedsConfirmation, AgentConfirmationRule.Of(Tool(effect, confirmation), Preview(), Limits(), askedByFlow: false));

    [Fact]
    public void Reading_NeverAsks_AndAFlowCanAskForAnyWrite()
    {
        Assert.Null(AgentConfirmationRule.Of(Tool(AgentToolEffect.Read, AgentConfirmation.Always), Preview(500), Limits(AgentAutonomy.Ask), askedByFlow: true));
        Assert.Null(AgentConfirmationRule.Of(Tool(AgentToolEffect.ReversibleWrite, AgentConfirmation.Never), Preview(), Limits(AgentAutonomy.Ask), askedByFlow: false));
        Assert.Equal("messages.send", AgentConfirmationRule.Of(Tool(AgentToolEffect.ReversibleWrite, AgentConfirmation.Never), Preview(code: "messages.send"), Limits(), askedByFlow: true));
    }
}
