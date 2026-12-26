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
    public void Question_AnsweredByHowTheRequestIsRead_IsSpared(string wrote, params string[] options) => Assert.True(BuilderSpareQuestions.IsOne(Ask(options), ToDoNow, wrote));

    [Theory]
    [InlineData("alza i prezzi del weekend", "Del 10%", "Del 20%")]
    [InlineData("a Casa Navigli metti 140 euro a notte dal 24 al 26 aprile", "140 euro", "180 euro")]
    [InlineData("a Casa Navigli metti 140 euro a notte dal 24 al 26 aprile", "Solo il fine settimana", "Tutte le notti")]
    [InlineData("metti 90 euro nel 2027 e 2029", "2027", "2028")]
    [InlineData("alza del 10% i prezzi dal 24 al 26", "Del 15%", "Del 20%")]
    [InlineData("metti 90 euro dal 2027 al 2029", "2027", "2028")]
    [InlineData("manda un messaggio a Ginevra e Luca", "Ginevra", "Luca", "Tutti e due")]
    [InlineData("alza i prezzi", "Casa Navigli")]
    [InlineData("alza i prezzi", "", "")]
    public void Question_WithAnAnswerNobodyGave_IsAsked(string wrote, params string[] options) => Assert.False(BuilderSpareQuestions.IsOne(Ask(options), ToDoNow, wrote));

    [Fact]
    public void Question_OfWhoDidNotUnderstand_IsAsked() =>
        Assert.False(BuilderSpareQuestions.IsOne(Ask("Sì", "No"), new Understanding { Intent = Understanding.Unclear }, "fallo"));

    [Fact]
    public void Question_WithNoAnswersToChooseFrom_IsAsked() =>
        Assert.False(BuilderSpareQuestions.IsOne(new SaidQuestion("Per quale casa?", "house", null), ToDoNow, "alza i prezzi di Casa Navigli"));

    private static SaidQuestion Ask(params string[] options) => new("Quali?", "choice", [.. options.Select(label => new SaidOption(label, null))]);
}
