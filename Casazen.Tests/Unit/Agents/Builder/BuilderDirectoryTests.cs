using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderDirectoryTests
{
    [Theory]
    [InlineData("marco", "Marco Riva TEST|Marco Sala TEST")]
    [InlineData("Marco Sala", "Marco Sala TEST")]
    [InlineData("marco riv", "Marco Riva TEST")]
    [InlineData("SPLENDOR", "Pulizie Splendor TEST")]
    [InlineData("Giuseppe", "")]
    [InlineData("  ", "")]
    public void Match_FindsEverybodyTheWordsCanMean(string words, string found) =>
        Assert.Equal(found.Split('|', StringSplitOptions.RemoveEmptyEntries), BuilderDirectory.Match(BuilderSamples.Places.Suppliers, words).Select(name => name.Label));

    [Theory]
    [InlineData("Se la sera Pulizie Splendor non risponde mandagli un promemoria", "Pulizie Splendor TEST")]
    [InlineData("Chiedi a Marco Sala o a Marco Riva", "Marco Sala TEST|Marco Riva TEST")]
    [InlineData("Chiedi a Marco", "")]
    [InlineData("Togli Giuseppe dalle pulizie", "")]
    [InlineData("Apri Casa Trastevere", "")]
    public void WrittenIn_FindsWhoIsCalledByTheirWholeName(string text, string found) =>
        Assert.Equal(found.Split('|', StringSplitOptions.RemoveEmptyEntries), BuilderDirectory.WrittenIn(text, BuilderSamples.Places).Select(name => name.Label));

    [Theory]
    [InlineData("Trastevere")]
    [InlineData("casa trastevere")]
    [InlineData("la casa trastevere di Roma")]
    public void Match_FindsAHouseHoweverItIsCalled(string words) =>
        Assert.Equal(BuilderSamples.Trastevere.Id, Assert.Single(BuilderDirectory.Match(BuilderSamples.Places.Houses, words)).Id);

    [Fact]
    public void Match_AWholeNameWinsOverALongerOne()
    {
        AgentRequestName[] houses = [BuilderSamples.Name(AgentRequestNameKind.House, "Casa Sole"), BuilderSamples.Name(AgentRequestNameKind.House, "Casa Sole e Mare")];

        Assert.Equal("Casa Sole", Assert.Single(BuilderDirectory.Match(houses, "casa sole")).Label);
        Assert.Equal(2, BuilderDirectory.Match(houses, "sole").Count);
    }
}
