using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderRecurrenceTests
{
    [Theory]
    [InlineData("Dopo ogni partenza trova qualcuno che pulisca", true)]
    [InlineData("ogni venerdì ordina la biancheria", true)]
    [InlineData("Every evening put the receipts in the right booking", true)]
    [InlineData("Trova qualcuno che pulisca domani", false)]
    [InlineData("Quante pulizie facciamo dopo ogni partenza", false)]
    [InlineData("Chi pulisce dopo ogni partenza?", false)]
    [InlineData("Mostrami gli incassi di ogni mese", false)]
    [InlineData("Scrivi a ogni ospite che oggi manca l'acqua", false)]
    public void IsAskedFor_LooksAtWhatHasToHappenEveryTime(string words, bool expected) => Assert.Equal(expected, BuilderRecurrence.IsAskedFor(words));
}
