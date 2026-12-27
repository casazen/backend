using Casazen.Infrastructure.Agents.External;
using Xunit;

namespace Casazen.Tests.Unit.Agents.External;

public class AgentLooseJsonTests
{
    [Theory]
    [InlineData("{\"status\":\"done\",\"text\":\"Fatto {tutto}\"", "{\"status\":\"done\",\"text\":\"Fatto {tutto}\"}")]
    [InlineData("Ecco: {\"question\":{\"options\":[{\"label\":\"Sì\"}", "{\"question\":{\"options\":[{\"label\":\"Sì\"}]}}")]
    [InlineData("{\"text\":\"a \\\" b\"\n", "{\"text\":\"a \\\" b\"}")]
    public void Closed_AddsTheBracketsThatAreMissing(string text, string whole) => Assert.Equal(whole, AgentLooseJson.Closed(text));

    [Theory]
    [InlineData("{\"status\":\"done\"}")]
    [InlineData("{\"status\":\"done\",\"text\":\"Fat")]
    [InlineData("{\"a\":[1}")]
    [InlineData("Non trovo la casa.")]
    [InlineData("{{{{{\"a\":1")]
    public void Closed_LeavesTheRestAsItIs(string text) => Assert.Equal(text, AgentLooseJson.Closed(text));

    [Theory]
    [InlineData("{status: \"done\", text: \"Arrivano in due: Ada, nota: tardi.\"}", "{\"status\": \"done\", \"text\": \"Arrivano in due: Ada, nota: tardi.\"}")]
    [InlineData("{ status: \"page\", page: {key: \"bookings\", filters: [{name: \"from\", value: \"2027-01-02\"}]}", "{ \"status\": \"page\", \"page\": {\"key\": \"bookings\", \"filters\": [{\"name\": \"from\", \"value\": \"2027-01-02\"}]}}")]
    [InlineData("{\"text\":\"Disse \\\"sì\\\", ora: 9\"}", "{\"text\":\"Disse \\\"sì\\\", ora: 9\"}")]
    [InlineData("Va bene, ecco: domani.", "Va bene, ecco: domani.")]
    public void Strict_PutsTheQuotesOnTheNamesOnly(string text, string json) => Assert.Equal(json, AgentLooseJson.Strict(text));

    [Theory]
    [InlineData("status: \"ask\", question: {\"text\": \"Per quale casa?\", \"kind\": \"house\"}", "{\"status\": \"ask\", \"question\": {\"text\": \"Per quale casa?\", \"kind\": \"house\"}}")]
    [InlineData(" \"status\": \"done\", \"text\": \"Fatto.\"}", "{\"status\": \"done\", \"text\": \"Fatto.\"}")]
    [InlineData("status: \"need\", functions: [\"bookings.search\"]", "{\"status\": \"need\", \"functions\": [\"bookings.search\"]}")]
    public void Strict_OpensTheObjectThatBeginsWithAMember(string text, string json) => Assert.Equal(json, AgentLooseJson.Strict(text));

    [Theory]
    [InlineData("Answer: {\"status\":\"done\",\"text\":\"Fatto.\"}")]
    [InlineData("Risposta: {\"status\": \"ask\", \"question\": {\"text\": \"Per quale casa?\"}}\n")]
    [InlineData("json: {\"status\":\"done\"} Fammi sapere se serve altro.")]
    [InlineData("plan: [{\"key\":\"a\"}]")]
    public void Strict_LeavesTheWordBeforeTheWholeAnswerOutOfIt(string text) => Assert.Equal(text, AgentLooseJson.Strict(text));

    [Fact]
    public void Strict_AWordBeforeAnAnswerCutAtTheEnd_ClosesTheAnswerOnly() =>
        Assert.Equal("{\"status\":\"done\",\"text\":\"Fatto.\"}", AgentLooseJson.Strict("Answer: {\"status\":\"done\",\"text\":\"Fatto.\""));

    [Fact]
    public void Strict_AFirstMemberThatIsAnObject_StillOpensTheObjectWhenOthersFollow() =>
        Assert.Equal(
            "{\"question\": {\"text\": \"Per quale casa?\"}, \"status\": \"ask\"}",
            AgentLooseJson.Strict("question: {\"text\": \"Per quale casa?\"}, status: \"ask\""));

    [Theory]
    [InlineData("Nota: domani arrivano in due.")]
    [InlineData("Orario: dalle 15 alle 20.")]
    [InlineData("status ask")]
    public void Strict_LeavesASentenceAsItIs(string text) => Assert.Equal(text, AgentLooseJson.Strict(text));
}
