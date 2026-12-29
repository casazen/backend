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
    [InlineData("Alza di 10 euro il prezzo di ogni sabato di agosto per Casa Brera")]
    [InlineData("ogni sabato d'agosto alza il prezzo di 10 euro")]
    [InlineData("Alza il prezzo di ogni sabato e domenica di luglio")]
    [InlineData("Metti 120 euro ogni giorno del mese di marzo")]
    [InlineData("Blocca ogni giorno della prossima settimana a Casa Brera")]
    [InlineData("Chiudi ogni sera di questa settimana")]
    [InlineData("Metti 120 euro ogni sera dal 3 al 10 agosto")]
    [InlineData("Alza il prezzo di ogni venerdì fino al 15 settembre")]
    [InlineData("Raise the price of every Saturday in August by 10 euros")]
    [InlineData("Close every day next week for Casa Brera")]
    [InlineData("Block every day from the 3rd to the 10th")]
    [InlineData("Set 120 euros every Friday until 15 September")]
    public void IsAskedFor_DaysOfAPeriodThatEnds_AreAJobOfNow(string words) => Assert.False(BuilderRecurrence.IsAskedFor(words));

    [Theory]
    [InlineData("Ogni venerdì ordina la biancheria per ogni sabato di agosto")]
    [InlineData("Ogni giorno dalle 8 alle 10 controlla le richieste")]
    [InlineData("Every day from 8 to 10 check the requests")]
    [InlineData("ogni domenica sera fammi l'elenco di chi arriva nei prossimi 7 giorni")]
    [InlineData("Every monday morning give me the list of who's arriving that week")]
    [InlineData("ogni venerdi pomeriggio fammi la lista dei lavori finiti in settimana dai fornitori")]
    [InlineData("Ogni sera scarica le ricevute di ISTAT e Alloggiati Web")]
    [InlineData("Dopo ogni partenza di agosto trova qualcuno che pulisca")]
    public void IsAskedFor_WhatGoesOnWithoutAnEnd_IsStillEveryTime(string words) => Assert.True(BuilderRecurrence.IsAskedFor(words));

    [Theory]
    [InlineData("appena gli ospiti escono chiama qualcuno x pulire", true)]
    [InlineData("quando un ospite arriva mandagli il codice", true)]
    [InlineData("quando partono gli ospiti chiedi una recensione", true)]
    [InlineData("As soon as the guests leave, call somebody to clean", true)]
    [InlineData("when a guest cancels tell me", true)]
    [InlineData("Quando gli ospiti arrivano il 12 marzo manda il codice", false)]
    [InlineData("Appena gli ospiti escono il 3 di aprile avvisa chi pulisce", false)]
    [InlineData("When the guests leave on June 12th tell me", false)]
    [InlineData("When a guest arrives on the 3rd of May notify me", false)]
    [InlineData("Quando gli ospiti arrivano il 22-01-2027 avvisami", false)]
    [InlineData("Quando gli ospiti arrivano dopo le 22 avvisami", true)]
    [InlineData("Quando gli ospiti escono domani chiama chi pulisce", false)]
    [InlineData("Quando gli ospiti arrivano il 12/01 manda il codice", false)]
    [InlineData("Quando arrivano gli ospiti?", false)]
    [InlineData("Dimmi quando gli ospiti escono", false)]
    [InlineData("Trova qualcuno che pulisca", false)]
    public void IsAboutEveryStay_LeavesOutTheWordsAboutOneOfThem(string words, bool expected) => Assert.Equal(expected, BuilderRecurrence.IsAboutEveryStay(words));
}
