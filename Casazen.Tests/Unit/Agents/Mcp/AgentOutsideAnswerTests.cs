using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Outside;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Mcp;

public class AgentOutsideAnswerTests
{
    // Inside CasaZen the code puts the amounts in the text of the AI; outside nobody would, and the person would read the reference.
    [Fact]
    public void Amounts_TakeThePlaceOfTheirReferences()
    {
        var answer = Answer("""{"rows":[{"day":"2027-01-05","net":"a1.1.net","withholding":null}],"total":"a1.total","open":true,"cite":{"a1.1.net":"1.250,00 €","a1.total":"1.300,50 €"}}""");

        Assert.Equal("""{"rows":[{"day":"2027-01-05","net":"1.250,00 €","withholding":null}],"total":"1.300,50 €","open":true}""", Text(answer));
    }

    [Theory]
    [InlineData("""{"houses":["Trullo Bianco"],"count":2}""")]
    [InlineData("""["a","b"]""")]
    public void Answer_WithNoAmountsToQuote_StaysAsItIs(string output) => Assert.Equal(output, Text(Answer(output)));

    [Fact]
    public void Contacts_AreHidden_AndTheAmountsStay()
    {
        var text = Text(Answer("""{"owner":"Rita Bianchi","email":"rita@example.com","net":"a1.net","cite":{"a1.net":"1.250,00 €"}}"""));

        Assert.DoesNotContain("rita@example.com", text, StringComparison.Ordinal);
        Assert.Contains("1.250,00 €", text, StringComparison.Ordinal);
        Assert.Contains("Rita Bianchi", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTool_SpeaksOfReferencesToAnAssistantOutside() => Assert.All(
        AgentParts.Tools.Where(tool => tool.Description.Contains($"«{AgentCitations.Member}»", StringComparison.Ordinal)),
        tool => Assert.Contains(AgentCitations.ByReference, tool.Description, StringComparison.Ordinal));

    private static AgentOutsideAnswer Answer(string output)
    {
        using var document = JsonDocument.Parse(output);
        return AgentOutsideTools.AnswerOf(new AgentToolResult(AgentStepOutcome.Ok, AgentReasons.Done, document.RootElement.Clone()));
    }

    private static string Text(AgentOutsideAnswer answer) => JsonSerializer.Serialize(answer.Output!.Value, AgentJson.Options);
}
