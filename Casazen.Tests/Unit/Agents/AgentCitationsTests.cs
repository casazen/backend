using Casazen.Core.Agents;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentCitationsTests
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.Ordinal) { ["paid.eur"] = "1.420,50 €", ["due.eur"] = "80 €" };

    [Fact]
    public void Of_CollectsTheAmountsOfEveryToolAndTheLastOneWins()
    {
        var known = AgentCitations.Of(
        [
            AgentJson.ToElement(new { outcome = "ok", output = new { cite = new Dictionary<string, string> { ["a"] = "1 €", ["b"] = "2 €" } } }),
            AgentJson.ToElement(new { outcome = "ok", output = new { cite = new Dictionary<string, string> { ["b"] = "3 €" } } }),
            AgentJson.ToElement(new { outcome = "ok", output = "un testo" }),
            AgentJson.ToElement(new { outcome = "rejected" }),
        ]);

        Assert.Equal([("a", "1 €"), ("b", "3 €")], known.OrderBy(amount => amount.Key, StringComparer.Ordinal).Select(amount => (amount.Key, amount.Value)));
    }

    [Theory]
    [InlineData("Pagati: {{paid.eur}}.", "Pagati: 1.420,50 €.")]
    [InlineData("{{ paid.eur }} e {{due.eur}}", "1.420,50 € e 80 €")]
    [InlineData("Dal 05/01/2027 alle 10:30, 7 notti, il 10% in più.", "Dal 05/01/2027 alle 10:30, 7 notti, il 10% in più.")]
    [InlineData("Gennaio 2027: 2 pagamenti.", "Gennaio 2027: 2 pagamenti.")]
    public void Text_HasTheAmountsOfTheService(string written, string expected) => Assert.Equal(expected, AgentCitations.Write(written, Known));

    [Theory]
    [InlineData("Pagati: 1.420,50 €.")]
    [InlineData("Pagati € 300.")]
    [InlineData("Pagati 300 euro.")]
    [InlineData("Pagati 300 CHF.")]
    [InlineData("Restano 1.420 da pagare.")]
    [InlineData("Restano 99,90 da pagare.")]
    [InlineData("Pagati: {{paid.chf}}.")]
    [InlineData("Pagati: {{paid.eur}}, cioè 1.420,50 €.")]
    public void AmountOfTheAi_IsNotAccepted(string written) => Assert.Null(AgentCitations.Write(written, Known));

    [Fact]
    public void WithoutAmountsToQuote_TheTextIsLeftAlone() =>
        Assert.Equal("Ho scritto 70 € come mi hai detto.", AgentCitations.Write("Ho scritto 70 € come mi hai detto.", new Dictionary<string, string>()));

    [Fact]
    public void Values_KeepOnlyTheNumbersATool_Gave()
    {
        var numbers = AgentCitations.NumbersIn([AgentJson.ToElement(new { nights = 7, houses = new[] { new { count = 2 } } })]);

        var good = AgentCitations.Write(AgentJson.ToElement(new { nights = 7, text = "{{due.eur}}", list = new object?[] { 2, true, null } }), Known, numbers);
        Assert.Equal("""{"nights":7,"text":"80 €","list":[2,true,null]}""", AgentJson.Serialize(good!.Value).Replace("\\u20AC", "€", StringComparison.Ordinal));
        Assert.Null(AgentCitations.Write(AgentJson.ToElement(new { nights = 8 }), Known, numbers));
        Assert.Null(AgentCitations.Write(AgentJson.ToElement(new { text = "300 €" }), Known, numbers));
    }
}
