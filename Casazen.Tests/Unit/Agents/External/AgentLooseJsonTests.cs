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
}
