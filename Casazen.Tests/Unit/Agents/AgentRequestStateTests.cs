using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentRequestStateTests
{
    private const int Most = 4;
    private const int MostForData = 10;

    [Theory]
    [InlineData("""{ "missing": ["channel", "price"], "next": "channel" }""", true)]
    [InlineData("""{ "missing": "name" }""", true)]
    [InlineData("""{ "missing": [] }""", false)]
    [InlineData("""{ "missing": "" }""", false)]
    [InlineData("""{ "missing": 3 }""", false)]
    [InlineData("""{ "bookings": [] }""", false)]
    [InlineData("null", false)]
    public void MayAsk_AfterTheMostQuestions_OnlyForWhatAFunctionSaysIsMissing(string output, bool expected)
    {
        var state = new AgentRequestState { Asked = Most, Turns = [Turn("bookings.create", output)] };

        Assert.Equal(expected, state.MayAsk(Most, MostForData));
    }

    [Fact]
    public void MayAsk_ForWhatIsMissing_HasAnEndToo()
    {
        var state = new AgentRequestState { Turns = [Turn("bookings.quote", """{ "missing": ["house"] }""")] };

        for (var question = 0; question < MostForData; question++)
        {
            Assert.True(state.MayAsk(Most, MostForData));
            state = state.CountingAQuestion();
        }

        Assert.Equal((false, 0), (state.MayAsk(Most, MostForData), state.Asked));
    }

    [Fact]
    public void CountingAQuestion_LooksAtTheLastAnswerOfEachFunction()
    {
        var missing = Turn("bookings.quote", """{ "missing": ["house"] }""");
        var complete = Turn("bookings.quote", """{ "missing": [] }""");

        var state = new AgentRequestState { Turns = [missing] }.CountingAQuestion();
        state = (state with { Turns = [missing, complete] }).CountingAQuestion();

        Assert.Equal((1, 1), (state.AskedForData, state.Asked));
    }

    [Fact]
    public void Form_CountsItsQuestionsApart_AndIsKeptUntilTheJobStartsAgain()
    {
        var need = new AgentToolNeed(AgentToolNeedKind.DayOrNumber, "checkOut", "Quando parte?") { OtherArguments = ["nights"], After = new DateOnly(2027, 1, 10) };
        var state = new AgentRequestState { Asked = Most, Form = new AgentRequestForm("bookings.create", AgentJson.ToElement(new { checkIn = "2027-01-10" }), need) };

        var stored = AgentRequestState.FromStored(state.CountingAQuestion().ToJson());

        Assert.Equal((true, Most, 1), (stored.MayAsk(Most, MostForData), stored.Asked, stored.AskedForData));
        Assert.Equal((need.Kind, need.Argument, need.Question, need.After, "nights"), (stored.Form!.Need!.Kind, stored.Form.Need.Argument, stored.Form.Need.Question, stored.Form.Need.After, Assert.Single(stored.Form.Need.OtherArguments)));
        Assert.Equal("2027-01-10", stored.Form.Input.GetProperty("checkIn").GetString());
        Assert.False((stored with { Form = stored.Form with { Need = null } }).MayAsk(Most, MostForData));
        Assert.Null(stored.Reopened().Form);
    }

    [Fact]
    public void Question_WithTheSameWords_IsAnotherOne()
    {
        var question = new AgentRequestQuestion("E poi?", AgentRequestQuestionKind.Text, AgentRequestQuestionPurpose.Detail);

        var (first, second) = (new AgentRequestState().Asking(question), new AgentRequestState().Asking(question));

        Assert.NotEqual(first.Question!.Id, second.Question!.Id);
        Assert.Equal(first.Question.Id, AgentRequestState.FromStored(first.ToJson()).Question!.Id);
    }

    [Fact]
    public void Question_KeptBeforeItHadAnIdentifier_CanStillBeAnswered()
    {
        const string Stored = """{ "question": { "text": "E poi?", "kind": "text", "purpose": "detail" } }""";

        Assert.False(string.IsNullOrEmpty(AgentRequestState.FromStored(Stored).Question!.Id));
    }

    private static AgentTurn Turn(string tool, string output) =>
        new("call_1", tool, AgentJson.Empty, AgentJson.ToElement(new { outcome = "ok", output = JsonDocument.Parse(output).RootElement }));
}
