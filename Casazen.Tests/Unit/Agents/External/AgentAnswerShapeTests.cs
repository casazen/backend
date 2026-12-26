using Casazen.Infrastructure.Agents.External;
using Xunit;

namespace Casazen.Tests.Unit.Agents.External;

public class AgentAnswerShapeTests
{
    [Theory]
    [InlineData("<tool_call><function=bookings.search><parameter=guest>Luca La Rocca</parameter>", "<tool_call><function=·><parameter=·>·</parameter>")]
    [InlineData("{\"status\":\"done\",\"text\":\"Luca arriva il 12 marzo, alle 9\"", "{\"status\":\"done\",\"text\":\"·\"")]
    [InlineData("luca.larocca@example.com\n+39 333 1234567", "· +·")]
    [InlineData("", "")]
    public void Of_KeepsTheFormAndNothingOfWhatWasSaid(string text, string shape) => Assert.Equal(shape, AgentAnswerShape.Of(text));

    [Fact]
    public void Of_ALongAnswer_KeepsItsStartAndItsEnd()
    {
        var shape = AgentAnswerShape.Of("<tool_call>" + string.Concat(Enumerable.Repeat("{casa}", 200)) + "</tool_call>");

        Assert.Equal(161, shape.Length);
        Assert.StartsWith("<tool_call>", shape, StringComparison.Ordinal);
        Assert.EndsWith("</tool_call>", shape, StringComparison.Ordinal);
    }
}
