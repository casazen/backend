using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderRecurrenceTests
{
    [Theory]
    [InlineData("Vuoi che lo faccia subito, oppure ogni volta che la casa è pronta?", true)]
    [InlineData("Do it now or every time?", true)]
    [InlineData("Per quale mese?", false)]
    public void OffersEveryTime_IsWhetherToDoItAlways(string question, bool offers) => Assert.Equal(offers, BuilderRecurrence.OffersEveryTime(new SaidQuestion(question, "choice", null)));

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

    [Theory]
    [InlineData("appena gli ospiti escono chiama qualcuno x pulire", true)]
    [InlineData("quando un ospite arriva mandagli il codice", true)]
    [InlineData("quando partono gli ospiti chiedi una recensione", true)]
    [InlineData("As soon as the guests leave, call somebody to clean", true)]
    [InlineData("when a guest cancels tell me", true)]
    [InlineData("Quando gli ospiti escono domani chiama chi pulisce", false)]
    [InlineData("Quando gli ospiti arrivano il 12/01 manda il codice", false)]
    [InlineData("Quando arrivano gli ospiti?", false)]
    [InlineData("Dimmi quando gli ospiti escono", false)]
    [InlineData("Trova qualcuno che pulisca", false)]
    public void IsAboutEveryStay_LeavesOutTheWordsAboutOneOfThem(string words, bool expected) => Assert.Equal(expected, BuilderRecurrence.IsAboutEveryStay(words));
}
