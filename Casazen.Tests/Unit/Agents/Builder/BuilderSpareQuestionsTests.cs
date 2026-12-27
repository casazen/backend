using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderSpareQuestionsTests
{
    private static readonly Understanding ToDoNow = new() { Intent = Understanding.Action, Functions = ["pricing.apply"] };

    [Theory]
    [InlineData("a Casa Navigli metti 140 euro a notte dal 24 al 26 aprile", "Notti del 24 e 25 aprile", "Notti del 24, 25 e 26 aprile")]
    [InlineData("sposta la pulizia di domani a giovedì o venerdì", "Giovedì", "Venerdì")]
    [InlineData("raise the prices of Casa Navigli from the 3rd to the 5th of May", "3 and 4 May", "3, 4 and 5 May")]
    [InlineData("metti 140 euro nelle notti 24-26", "Notti 24 e 25", "Notti 24, 25 e 26")]
    [InlineData("alza i prezzi di marzo", "Sì, tutto marzo", "No")]
    [InlineData("use the suggested prices for June", "Yes", "No, only the weekends")]
    [InlineData("a Casa Navigli metti 140 euro a notte dal 24 al 26 aprile", "Notti 24, 25, 26 aprile (checkout 27 aprile)", "Solo 24 e 25 aprile (checkout 26 aprile)")]
    [InlineData("raise the prices from the 3rd to the 5th of May", "Nights 3, 4 and 5 (check-out on the 6th)", "Only the first night, the 3rd")]
    [InlineData("a Casa Navigli metti 140 euro a notte dal 24 al 26 aprile", "Tre notti: 24, 25 e 26 aprile", "Due notti: 24 e 25 aprile")]
    [InlineData("prenota per 2 adulti e 1 bambino dal 3 al 5 maggio", "2 adulti", "2 adulti e 1 bambino")]
    [InlineData("metti 100 o 120 euro nelle notti 24-26", "100 euro", "120 euro")]
    [InlineData("togli lo sconto settimanale da Casa Trastevere", "Solo lo sconto settimanale", "Tutti gli sconti")]
    [InlineData("No check-ins on Sundays in July at Casa Navigli", "Solo la domenica", "Tutti i giorni di luglio")]
    [InlineData("close arrivals on Sundays in July", "Every day in July", "Only on Sundays")]
    public void Question_AnsweredByHowTheRequestIsRead_IsSpared(string wrote, params string[] options) => Assert.True(BuilderSpareQuestions.IsOne(Ask(options), ToDoNow, wrote));

    [Theory]
    [InlineData("alza i prezzi del weekend", "Del 10%", "Del 20%")]
    [InlineData("a Casa Navigli metti 140 euro a notte dal 24 al 26 aprile", "140 euro", "180 euro")]
    [InlineData("a Casa Navigli metti 140 euro a notte dal 24 al 26 aprile", "Solo il fine settimana", "Tutte le notti")]
    [InlineData("metti 90 euro nel 2027 e 2029", "2027", "2028")]
    [InlineData("alza del 10% i prezzi dal 24 al 26", "Del 15%", "Del 20%")]
    [InlineData("metti 90 euro dal 2027 al 2029", "2027", "2028")]
    [InlineData("manda un messaggio a Ginevra e Luca", "Ginevra", "Luca", "Tutti e due")]
    [InlineData("alza i prezzi dal 10 al 20 agosto", "Del 10%", "Del 15%", "Del 20%")]
    [InlineData("alza i prezzi dal 10 al 20 agosto", "10 euro", "20 euro")]
    [InlineData("prenota per 2-4 ospiti dal 3 al 5 maggio", "2 ospiti", "3 ospiti", "4 ospiti")]
    [InlineData("prenota per 2-4 ospiti dal 3 al 5 maggio", "2", "3", "4")]
    [InlineData("metti 120 euro il 2026-04-24", "Il 10", "Il 20")]
    [InlineData("pulizia dalle 15:00-18:00 del 20", "Alle 16", "Alle 17")]
    [InlineData("alza i prezzi dal 24 al 26 aprile", "Notti 24, 25 e 26 (checkout il 27)", "Anche il 28 e il 29")]
    [InlineData("alza i prezzi dal 24 al 26 aprile", "Notti 24 e 25 aprile", "Notti 24 e 25 maggio")]
    [InlineData("alza i prezzi dal 24 al 26 aprile", "24 notti", "26 notti")]
    [InlineData("alza del 10% i prezzi dal 24 al 26", "Del 24%", "Del 25%")]
    [InlineData("metti 140 euro il 24 e il 25", "Il 24", "Il 99999999999999999999")]
    [InlineData("alza i prezzi", "Casa Navigli")]
    [InlineData("alza i prezzi", "", "")]
    [InlineData("togli lo sconto settimanale da Casa Trastevere", "Solo lo sconto mensile", "Tutti gli sconti")]
    [InlineData("togli lo sconto settimanale", "Solo lo sconto settimanale", "Quello mensile")]
    [InlineData("chiudi gli arrivi di domenica", "Solo il sabato", "Tutti i giorni")]
    [InlineData("riempi i buchi del calendario", "Solo adesso", "Ogni lunedì automaticamente")]
    public void Question_WithAnAnswerNobodyGave_IsAsked(string wrote, params string[] options) => Assert.False(BuilderSpareQuestions.IsOne(Ask(options), ToDoNow, wrote));

    [Theory]
    [InlineData("riempi i buchi del calendario dei prossimi due mesi", true, true)]
    [InlineData("riempi i buchi del calendario ogni lunedì", true, false)]
    [InlineData("riempi i buchi del calendario", false, false)]
    public void Question_NowOrAlways_IsSparedToWhoWantsItOnce(string wrote, bool once, bool spared) =>
        Assert.Equal(spared, BuilderSpareQuestions.IsOne(Ask("Solo adesso", "Ogni lunedì automaticamente"), ToDoNow with { Once = once }, wrote));

    [Theory]
    [InlineData("Quali notti intendi?", true)]
    [InlineData("Fino a che giorno?", true)]
    [InlineData("Which nights?", true)]
    [InlineData("Il 4 o il 5 giugno?", true)]
    [InlineData("Quanti ospiti?", false)]
    [InlineData("Quanti siete?", false)]
    [InlineData("How many guests per night?", false)]
    [InlineData("Quante camere per notte?", false)]
    public void Question_AnsweredWithBareNumbers_IsSparedOnlyWhenItSpeaksOfTheirDays(string question, bool spared) =>
        Assert.Equal(spared, BuilderSpareQuestions.IsOne(new SaidQuestion(question, "choice", [new SaidOption("3", null), new SaidOption("4", null), new SaidOption("5", null)]), ToDoNow, "prenota a Casa Navigli dal 3 al 6 giugno"));

    [Theory]
    [InlineData("alza del 20% i prezzi", 20, false)]
    [InlineData("metti 20 euro in più", 20, false)]
    [InlineData("prenota per 20 ospiti", 20, false)]
    [InlineData("dal 20 al 22", 20, true)]
    [InlineData("il 20 dicembre", 20, true)]
    [InlineData("from the 20th to the 22nd", 22, true)]
    [InlineData("dal 20 al 22", 21, false)]
    [InlineData("dal 20 al 22, tel 3000000000", 20, true)]
    [InlineData("codice 99999999999999999999, il 20", 20, true)]
    [InlineData("arrivo il 20 e 2 notti", 20, true)]
    [InlineData("the 20th and 2 nights", 20, true)]
    [InlineData("arrivo il 20 e 2 notti", 2, false)]
    public void Number_ThatCountsNothingTheySay_IsWrittenAlone(string wrote, int number, bool alone) => Assert.Equal(alone, BuilderSpareQuestions.WritesAlone(number, wrote));

    [Theory]
    [InlineData("metti i prezzi consigliati x marzo a casa navigli", "Per quali giorni di marzo vuoi i prezzi consigliati? Tutto il mese o un periodo preciso?")]
    [InlineData("use the suggested prices for June", "The whole month or only some days?")]
    [InlineData("alza del 10% i prezzi di agosto", "Vuoi cambiare tutto agosto oppure solo alcuni giorni?")]
    [InlineData("sconta dicembre del 5%", "L'intero mese?")]
    public void Question_ThatOffersTheWholeOfTheMonthTheyNamed_IsSpared(string wrote, string question) =>
        Assert.True(BuilderSpareQuestions.IsOne(new SaidQuestion(question, "text", null), ToDoNow, wrote));

    [Fact]
    public void Question_ThatOffersTheWholeOfTheirMonthAmongItsAnswers_IsSpared() =>
        Assert.True(BuilderSpareQuestions.IsOne(new SaidQuestion("Quali giorni?", "choice", [new SaidOption("Tutto marzo", null), new SaidOption("Solo i fine settimana", null)]), ToDoNow, "alza i prezzi di marzo"));

    [Theory]
    [InlineData("metti i prezzi consigliati a casa navigli", "Per quali giorni? Tutto il mese o un periodo preciso?")]
    [InlineData("sposta la prenotazione di Quaranta a marzo", "In quali giorni di marzo?")]
    [InlineData("alza i prezzi di marzo", "Tutto aprile o solo alcuni giorni?")]
    [InlineData("alza i prezzi di marzo", "Per tutte le case?")]
    public void Question_AboutDaysNobodyNamed_IsAsked(string wrote, string question) =>
        Assert.False(BuilderSpareQuestions.IsOne(new SaidQuestion(question, "text", null), ToDoNow, wrote));

    [Theory]
    [InlineData("Vuoi che applichi il nuovo prezzo del 20% per le 4 notti dal 30 dicembre al 2 gennaio?", true)]
    [InlineData("Procedo?", true)]
    [InlineData("Do you want me to apply the new prices?", true)]
    [InlineData("Should I cancel the booking?", true)]
    [InlineData("Confermi la cancellazione?", true)]
    [InlineData("Sei sicuro di voler cancellare?", true)]
    [InlineData("Vuoi che lo applichi a tutte le case o solo a Trastevere?", false)]
    [InlineData("Should I raise the prices or lower them?", false)]
    [InlineData("Per quale casa?", false)]
    [InlineData("Di quanto vuoi alzare i prezzi?", false)]
    public void Question_WrittenWithoutAnswers_IsOnlyForAYes_WhenItOffersNothingElse(string question, bool onlyAYes) =>
        Assert.Equal(onlyAYes, BuilderSpareQuestions.AsksOnlyForAYes(new SaidQuestion(question, "text", null)));

    [Theory]
    [InlineData(true, "Sì, applica", "No, lascia com'è")]
    [InlineData(true, "No", "Yes, go ahead")]
    [InlineData(false, "Del 10%", "Del 20%")]
    [InlineData(false, "Sì", "No", "Solo il weekend")]
    public void Question_WithAnswers_IsOnlyForAYes_WhenTheyAreAYesAndANo(bool onlyAYes, params string[] options) =>
        Assert.Equal(onlyAYes, BuilderSpareQuestions.AsksOnlyForAYes(Ask(options)));

    [Theory]
    [InlineData("alza a 90 il limite di spesa per le pulizie", "90 € è per ogni pulizia o è il totale mensile?", true)]
    [InlineData("raise the cleaning cap to 90", "Is 90 for each cleaning or for the whole month?", true)]
    [InlineData("alza a 90 il limite di spesa per le pulizie", "Per quali case?", false)]
    [InlineData("alza a 90 il limite di spesa per le pulizie", "Vuoi 80 o 100?", false)]
    [InlineData("alza il limite di spesa per le pulizie", "90 € per ogni pulizia?", false)]
    [InlineData("quando una prenotazione supera i 500 euro ordina un cesto", "500 euro per prenotazione o al mese?", false)]
    public void Question_OnTheAmountTheyWrote_HasNothingToChoose(string wrote, string question, bool theirs) =>
        Assert.Equal(theirs, BuilderSpareQuestions.AsksOfTheirAmount(new SaidQuestion(question, "choice", null), wrote));

    [Fact]
    public void Question_ThatNamesTheirAmountOnlyAmongItsAnswers_HasNothingToChoose() =>
        Assert.True(BuilderSpareQuestions.AsksOfTheirAmount(
            new SaidQuestion("Come vale il limite?", "choice", [new SaidOption("90 € per ogni pulizia", null), new SaidOption("90 € al mese", null)]), "alza a 90 il limite di spesa per le pulizie"));

    [Fact]
    public void Question_OfWhoDidNotUnderstand_IsAsked() =>
        Assert.False(BuilderSpareQuestions.IsOne(Ask("Sì", "No"), new Understanding { Intent = Understanding.Unclear }, "fallo"));

    [Theory]
    [InlineData("ricorda che a Casa Navigli il check-in è dalle 15 alle 20", "Sì", "No")]
    [InlineData("ricorda che le pulizie le fa Ada o Bruno", "Ada", "Bruno")]
    public void Question_AboutWhatIsRemembered_IsAsked(string wrote, params string[] options) =>
        Assert.False(BuilderSpareQuestions.IsOne(Ask(options), new Understanding { Intent = Understanding.Remember }, wrote));

    [Fact]
    public void Question_WithNoAnswersToChooseFrom_IsAsked() =>
        Assert.False(BuilderSpareQuestions.IsOne(new SaidQuestion("Per quale casa?", "house", null), ToDoNow, "alza i prezzi di Casa Navigli"));

    [Theory]
    [InlineData("alza a 90 il limite di spesa per le pulizie", true)]
    [InlineData("raise the cleaning cap to 90", true)]
    [InlineData("massimo 80 per pulizia, sopra chiedimi", true)]
    [InlineData("porta il tetto delle pulizie a 120 euro", true)]
    [InlineData("alza il limite di spesa per le pulizie", false)]
    [InlineData("alza a 90 o 100 il limite", false)]
    [InlineData("alza del 20% i prezzi", false)]
    [InlineData("alle 18 manda il riepilogo", false)]
    [InlineData("manda un promemoria a 3 fornitori", false)]
    [InlineData("il limite vale per soggiorni di 2 notti", false)]
    [InlineData("90 è il limite", false)]
    [InlineData("quando una prenotazione supera i 500 euro ordina un cesto", false)]
    [InlineData("when a booking is over 500 order a basket", false)]
    [InlineData("sopra 100 euro chiedimi", true)]
    public void Amount_IsTheOnlyNumberTheyWrote_AfterAWordThatBringsOne(string wrote, bool says) => Assert.Equal(says, BuilderSpareQuestions.SaysTheAmount(wrote));

    [Theory]
    [InlineData("Ordina un cesto di benvenuto fino a 30 euro", true, 30)]
    [InlineData("Offri una notte in più a 70 euro se la casa resta libera", true, 70)]
    [InlineData("Accetta i preventivi delle pulizie, sopra i 100 euro chiedimi", true, 100)]
    [InlineData("Chiedimi se il preventivo supera i 100 €", true, 100)]
    [InlineData("Paga chi pulisce senza superare gli 80 euro", true, 80)]
    [InlineData("Non più di 80 euro a pulizia", true, 80)]
    [InlineData("Accept the quotes up to 100 euros", true, 100)]
    [InlineData("Ask me when the quote is above 100 euros", true, 100)]
    [InlineData("Never pay more than 1.200 euro", true, 1200)]
    [InlineData("Quando una prenotazione supera i 500 euro ordina un cesto di benvenuto", false, 500)]
    [InlineData("Se il soggiorno vale più di 1.500 euro manda un regalo", false, 1500)]
    [InlineData("Per le prenotazioni oltre i 300 € prepara una bottiglia", false, 300)]
    [InlineData("When a booking is over 500 euros order a welcome basket", false, 500)]
    [InlineData("For stays of at least 800 euros send a gift", false, 800)]
    public void Amount_SomethingIsOnlyComparedWith_IsNotTheMostAFlowSpends(string wrote, bool spends, int amount)
    {
        Assert.Equal(spends, BuilderSpareQuestions.SaysMoneyToSpend(wrote));
        Assert.Equal(spends, BuilderPlanReader.Amounts(wrote).Contains(amount));
        Assert.True(BuilderPlanReader.Numbers(wrote).Contains(amount));
    }

    [Theory]
    [InlineData("Quando una prenotazione supera i 500 euro ordina un cesto di benvenuto fino a 30 euro", 30, 500)]
    [InlineData("3 giorni prima dell'arrivo ordina la spesa, massimo 40", 40, 3)]
    [InlineData("Alza del 20% i prezzi e spendi al massimo 50 euro in pubblicità", 50, 20)]
    [InlineData("Per 2 ospiti ordina un cesto da 25 euro", 25, 2)]
    public void Amount_IsTheOneThatMayBeSpent_AmongTheNumbersTheyWrote(string wrote, int spent, int other)
    {
        var amounts = BuilderPlanReader.Amounts(wrote);

        Assert.True(amounts.Contains(spent));
        Assert.False(amounts.Contains(other));
    }

    [Theory]
    [InlineData("togli gli sconti per i soggiorni lunghi", true, "Tutti gli sconti", "Solo alcuni")]
    [InlineData("togli gli sconti per i soggiorni lunghi", true, "Solo alcuni", "Tutti gli sconti")]
    [InlineData("remove my long stay discounts", true, "All of them", "Only some of them")]
    [InlineData("metti il 10% per chi resta 7 notti", true, "Solo 7 notti o più", "Anche altri scaglioni")]
    [InlineData("add the late arrival hours to the guide", true, "Yes, add it to check-out hours", "No, add it somewhere else")]
    [InlineData("scrivi nella guida dove sta il contatore", true, "Casa", "Un'altra sezione")]
    [InlineData("alza i prezzi", false, "Tutti del 10%", "Solo alcuni")]
    [InlineData("alza i prezzi del 10%", false, "Casa Navigli", "Un'altra casa")]
    [InlineData("togli gli sconti", false, "Sconto settimanale", "Sconto mensile")]
    public void Question_WhetherTheyMeantOnlyAPart_IsNotAsked(string wrote, bool spared, params string[] options) =>
        Assert.Equal(spared, BuilderSpareQuestions.IsOne(Ask(options), ToDoNow, wrote));

    private static SaidQuestion Ask(params string[] options) => new("Quali?", "choice", [.. options.Select(label => new SaidOption(label, null))]);
}
