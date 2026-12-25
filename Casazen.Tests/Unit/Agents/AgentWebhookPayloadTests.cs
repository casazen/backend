using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentWebhookPayloadTests
{
    private const string Hidden = "[ospite_1]";

    [Theory]
    [InlineData("""{"ospite":"Maria Rossi"}""")]
    [InlineData("""{"ospiti":["Maria Rossi"]}""")]
    [InlineData("""{"guest":{"name":"Maria Rossi"}}""")]
    [InlineData("""{"nome":"Maria","cognome":"Rossi"}""")]
    [InlineData("""{"nominativo":"Maria Rossi","nota":"Maria Rossi arriva tardi"}""")]
    [InlineData("""{"dettagli":[{"first_name":"Maria","lastName":"Rossi"}]}""")]
    public async Task Build_WithoutTheYesForTheGuests_HidesAPersonNobodyKnows(string output)
    {
        var body = await BodyAsync(output);

        Assert.DoesNotContain("maria", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rossi", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Build_WithoutTheYesForTheGuests_HidesTheGuestsOfTheOrganizationWhereverTheyAre()
    {
        var body = await BodyAsync("""{"nota":"Anna Verdi arriva alle 22, tel. +39 333 1234567","conteggi":{"Anna Verdi":2}}""", known: "Anna Verdi");

        Assert.DoesNotContain("Verdi", body, StringComparison.Ordinal);
        Assert.DoesNotContain("1234567", body, StringComparison.Ordinal);
        Assert.Contains($"{Hidden} arriva alle 22", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_WithoutTheYesForTheGuests_HidesThePeopleOfTheCaseAlsoByTheirFirstName()
    {
        var body = await BodyAsync("""{"nota":"Chiara arriva tardi"}""", ofTheCase: "Chiara Neri");

        Assert.DoesNotContain("Chiara", body, StringComparison.Ordinal);
        Assert.Contains("arriva tardi", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_WithoutTheYesForTheGuests_LeavesTheWork()
    {
        const string Work = """{"articoli":[{"nome":"Lenzuola matrimoniali","pezzi":4}],"persone":"4","ospiti":2,"giorno":"2026-12-28","urgente":true}""";

        Assert.Equal(Work, JsonDocument.Parse(await BodyAsync(Work)).RootElement.GetProperty("data").GetProperty("conti").GetRawText());
    }

    [Fact]
    public async Task Build_WithTheYesForTheGuests_LeavesThemToo()
    {
        Assert.Contains("Maria Rossi", await BodyAsync("""{"ospite":"Maria Rossi"}""", withGuests: true), StringComparison.Ordinal);
    }

    private static async Task<string> BodyAsync(string output, bool withGuests = false, string? known = null, string? ofTheCase = null)
    {
        var directory = new Mock<IAgentNameDirectory>();
        directory.Setup(people => people.FindAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(known is null ? [] : [new AgentPromptPerson(AgentPersonKind.Guest, known)]);
        var subjects = new Mock<IAgentSubjects>();
        subjects.Setup(cases => cases.PeopleAsync(It.IsAny<Guid>(), It.IsAny<AgentSubject>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ofTheCase is null ? [] : [new AgentPromptPerson(AgentPersonKind.Guest, ofTheCase)]);
        var step = new AgentFlowStep { Key = "avviso", Kind = AgentStepKind.Webhook, Target = "lavanderia.example.com" };
        var now = new DateTime(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);
        var context = new AgentStepContext(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Biancheria", new AgentFlowDefinition { Steps = [step] }, step, new AgentSubject(AgentSubjectTypes.Booking, Guid.NewGuid()),
            "auth0|test", 1, "run:1", new AgentExecutionLimits(12, 0, null, "EUR", AgentAutonomy.WithinLimits, [], null),
            new Dictionary<string, JsonElement> { ["conti"] = JsonDocument.Parse(output).RootElement }, new AgentStepMemory(), null, now, now.AddDays(1), 0, 0, DryRun: false);
        return Encoding.UTF8.GetString(await new AgentWebhookPayload(directory.Object, subjects.Object).BuildAsync(context, "msg_1", withGuests, CancellationToken.None));
    }
}
