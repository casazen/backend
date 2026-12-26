using Casazen.Infrastructure.Agents.External;
using Xunit;

namespace Casazen.Tests.Unit.Agents.External;

public class AgentJsonEndingTests
{
    [Theory]
    [InlineData("{\"status\":\"done\",\"text\":\"Fatto {tutto}\"", "{\"status\":\"done\",\"text\":\"Fatto {tutto}\"}")]
    [InlineData("Ecco: {\"question\":{\"options\":[{\"label\":\"Sì\"}", "{\"question\":{\"options\":[{\"label\":\"Sì\"}]}}")]
    [InlineData("{\"text\":\"a \\\" b\"\n", "{\"text\":\"a \\\" b\"}")]
    public void Closed_AddsTheBracketsThatAreMissing(string text, string whole) => Assert.Equal(whole, AgentJsonEnding.Closed(text));

    [Theory]
    [InlineData("{\"status\":\"done\"}")]
    [InlineData("{\"status\":\"done\",\"text\":\"Fat")]
    [InlineData("{\"a\":[1}")]
    [InlineData("Non trovo la casa.")]
    [InlineData("{{{{{\"a\":1")]
    public void Closed_LeavesTheRestAsItIs(string text) => Assert.Equal(text, AgentJsonEnding.Closed(text));
}
