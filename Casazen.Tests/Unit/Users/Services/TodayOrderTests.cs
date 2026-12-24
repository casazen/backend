using Casazen.Core.Users.Services;
using Xunit;

namespace Casazen.Tests.Unit.Users.Services;

public class TodayOrderTests
{
    [Fact]
    public void Parse_StoredOrder_ComesBackAsItWas() =>
        Assert.Equal(["money", "answers", "homes", "rest"], TodayOrder.Parse(TodayOrder.Format(["money", "answers", "homes", "rest"])));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("money,answers")]
    [InlineData("money,money,homes,rest")]
    [InlineData("arrivals,money,answers,homes")]
    public void Parse_AnythingElse_IsTheSuggestedOrder(string? stored) => Assert.Null(TodayOrder.Parse(stored));
}
