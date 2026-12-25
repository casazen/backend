using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Agents.Builder;
using Casazen.Tests.Integration.Postgres;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Knowledge;

public class AskAboutCasazenPostgresTests(AgentBuilderFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderFactory>
{
    [PostgresFact]
    public async Task Question_AboutHowCasazenWorks_IsAnsweredWithTheGuide()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("action", "Sapere come aggiungere un collaboratore al team", functions: ["help.search"]),
            new Call("help.search", new HelpSearchInput("aggiungere un collaboratore al team", "it")),
            Done("Lo inviti dal team della tua organizzazione."));

        var done = await StartAsync(Client(world.OwnerId), "come aggiungo un collaboratore?");

        Assert.Equal(("done", 0), (StatusOf(done), script.Remaining));
        Assert.Contains("help.search", script.Requests[0].System, StringComparison.Ordinal);
        var read = script.Requests[2].Messages[^1].Content;
        Assert.Contains("\"kind\":\"guide\"", read, StringComparison.Ordinal);
        Assert.Contains("Agency", read, StringComparison.Ordinal);
    }
}
