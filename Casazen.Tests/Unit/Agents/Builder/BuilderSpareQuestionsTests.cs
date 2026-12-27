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
    [InlineData("prenota per 2 adulti e 1 bambino dal 3 al 5 maggio", "2 adulti", "2 adulti e 1 bambino")]
    [InlineData("metti 100 o 120 euro nelle notti 24-26", "100 euro", "120 euro")]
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
    public void Question_WithAnAnswerNobodyGave_IsAsked(string wrote, params string[] options) => Assert.False(BuilderSpareQuestions.IsOne(Ask(options), ToDoNow, wrote));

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
    public void Amount_IsTheOnlyNumberTheyWrote_AfterAWordThatBringsOne(string wrote, bool says) => Assert.Equal(says, BuilderSpareQuestions.SaysTheAmount(wrote));

    private static SaidQuestion Ask(params string[] options) => new("Quali?", "choice", [.. options.Select(label => new SaidOption(label, null))]);
}
