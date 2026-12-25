using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentScriptFunctionsTests
{
    [Theory]
    [InlineData("bookings.arrivals", "bookings.arrivals")]
    [InlineData("cleaning.find_window", "cleaning.findWindow")]
    [InlineData("alloggiati.receipt.fetch_all_2", "alloggiati.receipt.fetchAll2")]
    public void ToJavaScript_CatalogueName_BecomesCamelCase(string tool, string expected) =>
        Assert.Equal(expected, AgentScriptFunctions.ToJavaScript(tool));

    [Fact]
    public void ByJavaScriptName_DeclaredTwice_KeepsOne()
    {
        var names = AgentScriptFunctions.ByJavaScriptName(["cleaning.find_window", "cleaning.find_window", "bookings.arrivals"]);

        Assert.NotNull(names);
        Assert.Equal(["bookings.arrivals", "cleaning.findWindow"], names.Keys);
        Assert.Equal("cleaning.find_window", names["cleaning.findWindow"]);
    }

    [Fact]
    public void ByJavaScriptName_NothingDeclared_IsAValidPureCalculation() => Assert.Empty(AgentScriptFunctions.ByJavaScriptName([])!);

    [Theory]
    [InlineData("arrivals")]
    [InlineData("Bookings.arrivals")]
    [InlineData("bookings.findWindow")]
    [InlineData("bookings.")]
    [InlineData("bookings..arrivals")]
    [InlineData("bookings.__proto__")]
    [InlineData("bookings.arrivals\n")]
    [InlineData("bookings.a\"]")]
    [InlineData("")]
    public void ByJavaScriptName_NameOutsideTheCatalogueForm_IsRefused(string tool) => Assert.Null(AgentScriptFunctions.ByJavaScriptName([tool]));

    [Fact]
    public void ByJavaScriptName_TwoToolsWithTheSameScriptName_AreRefused() =>
        Assert.Null(AgentScriptFunctions.ByJavaScriptName(["a.find_2", "a.find2"]));

    [Fact]
    public void ByJavaScriptName_FunctionThatIsAlsoAGroup_IsRefused() =>
        Assert.Null(AgentScriptFunctions.ByJavaScriptName(["istat.outcome", "istat.outcome.fetch"]));
}
