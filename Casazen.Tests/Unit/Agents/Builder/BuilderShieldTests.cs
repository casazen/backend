using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderShieldTests
{
    [Theory]
    [InlineData("Crea una prenotazione per Luca La Rocca", "Luca La Rocca")]
    [InlineData("Scrivi a Maria De Luca e a Jean-Pierre", "Maria De Luca")]
    [InlineData("L'ospite Anna O’Brien arriva alle 9", "Anna O’Brien")]
    [InlineData("prepara tutto per Ángel Muñoz", "Ángel Muñoz")]
    public void FullNames_FindsSomebodyNobodyKnows(string text, string name) => Assert.Contains(name, BuilderShield.FullNames(text, new HashSet<string>()));

    [Theory]
    [InlineData("Cambia i prezzi di Casa Trastevere")]
    [InlineData("Manda i dati ad Alloggiati Web")]
    [InlineData("OGNI VENERDI ORDINA LA BIANCHERIA")]
    [InlineData("ogni lunedi dimmi ke case sn libere")]
    [InlineData("Quando un ospite parte chiama chi pulisce")]
    public void FullNames_LeavesTheWordsOfTheBusiness(string text) =>
        Assert.Empty(BuilderShield.FullNames(text, new HashSet<string> { "casa", "trastevere", "alloggiati", "web" }));

    [Theory]
    [InlineData("scrivi a ginevra che il taxi passa alle 9", "ginevra")]
    [InlineData("Scrivi a Marco che arrivo", "Marco")]
    public void For_AFirstNameAlone_IsHidden(string text, string name)
    {
        var shield = BuilderShield.For(BuilderSamples.Places, AgentRequestState.StartingFrom(text), BuilderSamples.Abilities);
        var hidden = shield.Protect(text);

        Assert.DoesNotContain(name, hidden, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(text, shield.Restore(hidden));
    }

    [Fact]
    public void GivenNames_LeavesATownWithTheSameName() => Assert.Empty(BuilderShield.GivenNames("le case di elena", new HashSet<string> { "elena" }));

    [Fact]
    public void For_HidesEverybodyAndGivesThemBackWithTheSamePlaceholderInEveryTurn()
    {
        var first = AgentRequestState.StartingFrom("Crea una prenotazione per Luca La Rocca, la pulizia la fa Marco Riva TEST");
        var second = first.Said(AgentRequestMessage.Casazen, "In quale casa dorme Luca La Rocca?").Said(AgentRequestMessage.You, "A Casa Trastevere. Avvisa Marco Riva TEST e Ada Neri");

        var before = BuilderShield.For(BuilderSamples.Places, first, BuilderSamples.Abilities);
        var after = BuilderShield.For(BuilderSamples.Places, second, BuilderSamples.Abilities);

        foreach (var name in new[] { "Luca La Rocca", "Marco Riva TEST" })
        {
            var hidden = before.Protect(name);
            Assert.StartsWith("[", hidden);
            Assert.Equal(hidden, after.Protect(name));
            Assert.Equal(name, after.Restore(hidden));
        }

        Assert.Equal("Casa Trastevere", after.Protect("Casa Trastevere"));
        Assert.DoesNotContain("Neri", after.Protect("Avvisa Ada Neri"));
    }

    [Theory]
    [InlineData("Se la sera Marco Riva non risponde, mandagli un promemoria", "[fornitore_1", "Marco Riva")]
    [InlineData("Avvisa Marco Bianchi quando la casa è pronta", "[persona_1", "Marco Bianchi")]
    public void For_PartOfTheNameOfASupplier_IsStillThatSupplier(string text, string placeholder, string name)
    {
        var hidden = BuilderShield.For(BuilderSamples.Places, AgentRequestState.StartingFrom(text), BuilderSamples.Abilities).Protect(text);

        Assert.Contains(placeholder, hidden);
        Assert.DoesNotContain(name, hidden);
    }
}
