using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderScriptPlaceTests
{
    private const string Code = "const all = casazen.bookings.search({});\nreturn all.items.map(x => x.id);";

    [Theory]
    [InlineData(1, 12, "casazen.bookings.search({});")]
    [InlineData(2, 0, "return all.items.map(x => x.id);")]
    [InlineData(2, 500, "return all.items.map(x => x.id);")]
    [InlineData(3, 0, null)]
    [InlineData(0, 0, null)]
    [InlineData(1, -1, null)]
    public void Of_IsThePieceWhereTheScriptStopped(int line, int column, string? piece) => Assert.Equal(piece, BuilderScriptPlace.Of(Code, new AgentScriptPosition(line, column)));

    [Fact]
    public void Of_WithoutAPosition_IsNothing() => Assert.Null(BuilderScriptPlace.Of(Code, null));

    [Fact]
    public void Of_ALongLine_IsCutShort() => Assert.Equal(80, BuilderScriptPlace.Of(new string('a', 300), new AgentScriptPosition(1, 0))!.Length);
}
