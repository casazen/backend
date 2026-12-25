using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFunctionChangeTests
{
    private const string Closed = """{"type":"object","properties":{"who":{"type":"string"},"kind":{"enum":["a","b"]}},"required":["who","kind"],"additionalProperties":false}""";

    [Theory]
    [InlineData("""{"type":"object","properties":{"who":{"type":"string"},"kind":{"enum":["a","b"]}},"required":["kind","who"],"additionalProperties":false}""")]
    [InlineData("""{"type":"object","properties":{"who":{"type":"string","description":"Chi"},"kind":{"enum":["a","b","c"]},"colour":{"type":"string"}},"required":["who"],"additionalProperties":false}""")]
    public void TakesTheSameCalls_WhenNothingOldIsRefused_IsTrue(string latest) => Assert.True(Change(Closed, latest).TakesTheSameCalls);

    [Theory]
    [InlineData("""{"type":"object","properties":{"supplier":{"type":"string"},"kind":{"enum":["a","b"]}},"required":["supplier","kind"],"additionalProperties":false}""")]
    [InlineData("""{"type":"object","properties":{"who":{"type":"string"},"kind":{"enum":["a","b"]},"date":{"type":"string"}},"required":["who","kind","date"],"additionalProperties":false}""")]
    [InlineData("""{"type":"object","properties":{"who":{"type":"number"},"kind":{"enum":["a","b"]}},"required":["who","kind"],"additionalProperties":false}""")]
    [InlineData("""{"type":"object","properties":{"who":{"type":"string"},"kind":{"enum":["a"]}},"required":["who","kind"],"additionalProperties":false}""")]
    [InlineData("""{"type":"object","properties":{"who":{"type":"string","maxLength":5},"kind":{"enum":["a","b"]}},"required":["who","kind"],"additionalProperties":false}""")]
    public void TakesTheSameCalls_WhenAnOldCallCouldBeRefused_IsFalse(string latest) => Assert.False(Change(Closed, latest).TakesTheSameCalls);

    [Fact]
    public void TakesTheSameCalls_WhenAnyMemberWasAccepted_IsFalseForAMemberNowDescribed() =>
        Assert.False(Change("""{"type":"object"}""", """{"type":"object","properties":{"who":{"type":"string"}}}""").TakesTheSameCalls);

    [Fact]
    public void TakesTheSameCalls_WithoutTheVersionInUse_IsFalse() => Assert.False(new AgentFunctionChange("a.b", 1, null, Tool(Closed, 2)).TakesTheSameCalls);

    [Theory]
    [InlineData(AgentToolEffect.ReversibleWrite, AgentConfirmation.OverLimit, "property.write", false)]
    [InlineData(AgentToolEffect.Read, AgentConfirmation.Always, "property.write", false)]
    [InlineData(AgentToolEffect.ExternalSend, AgentConfirmation.OverLimit, "property.write", true)]
    [InlineData(AgentToolEffect.ReversibleWrite, AgentConfirmation.Never, "property.write", true)]
    [InlineData(AgentToolEffect.ReversibleWrite, AgentConfirmation.OverLimit, "org.write", true)]
    public void NeedsConsent_OnlyWhenTheFunctionDoesMoreOrAsksLess(AgentToolEffect effect, AgentConfirmation confirmation, string permission, bool expected)
    {
        var latest = Tool(Closed, 2) with { Effect = effect, Confirmation = confirmation, Permission = permission };

        Assert.Equal(expected, new AgentFunctionChange("a.b", 1, Tool(Closed, 1), latest).NeedsConsent);
    }

    [Fact]
    public void NeedsConsent_WhenThereIsNothingToCompareWith_IsTrue()
    {
        Assert.True(new AgentFunctionChange("a.b", 1, null, Tool(Closed, 2)).NeedsConsent);
        Assert.True(new AgentFunctionChange("a.b", 1, Tool(Closed, 1), null).NeedsConsent);
    }

    private static AgentFunctionChange Change(string used, string latest) => new("a.b", 1, Tool(used, 1), Tool(latest, 2));

    private static AgentToolDescriptor Tool(string schema, int version) =>
        new("a.b", version, AgentToolEffect.ReversibleWrite, "property.write", null, schema, AgentConfirmation.OverLimit, "Does it.");
}
