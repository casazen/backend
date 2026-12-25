using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderShortlistTests
{
    private static readonly BuilderShortlist Near = new(BuilderWholeCatalog.Abilities);

    public static IEnumerable<object[]> Needed =>
        AgentRequestExamples.All.Where(example => example.Needs is { } name && BuilderWholeCatalog.Abilities.Find(name) is not null).Select(example => new object[] { example.Text, example.Needs! });

    [Theory]
    [MemberData(nameof(Needed))]
    [InlineData("Quante case si liberano domani?", "calendar.availability")]
    [InlineData("chi arriva nei prossimi giorni?", "bookings.arrivals")]
    [InlineData("Which nights are free in August?", "calendar.availability")]
    [InlineData("hanno mandato le foto della pulizia?", "cleaning.proof")]
    [InlineData("chiedi a un idraulico di passare", "supplier.request")]
    public void Functions_AreFoundByTheWordsOfAPerson(string words, string function) => Assert.Contains(function, Near.Functions(words));

    [Theory]
    [InlineData("prenotazioni dei prossimi 7 giorni", "bookings")]
    [InlineData("Devo aggiungere un nuovo appartamento, mi aiuti?", "house_new")]
    [InlineData("Adegua i prezzi di Casa Navigli per Capodanno", "house_prices")]
    [InlineData("Fammi vedere i pagamenti di gennaio 2027 al proprietario Belfiore", "owner_month")]
    [InlineData("Add a new apartment", "house_new")]
    public void Pages_AreFoundByTheWordsOfAPerson(string words, string page) => Assert.Contains(page, Near.Pages(words).Select(found => found.Key));

    [Fact]
    public void Functions_OfARequestAboutThreeAreas_AreOfAllThree()
    {
        var found = Near.Functions("Dopo la partenza fai pulire la casa, scrivi all'ospite per la recensione e prepara il pagamento del fornitore");

        Assert.True(found.Count <= BuilderShortlist.MostFunctions);
        var areas = found.Select(name => name.Split('.')[0]).ToHashSet();
        Assert.Contains("supplier", areas);
        Assert.Contains("cleaning", areas);
        Assert.True(areas.Overlaps(["guests", "reviews", "messages"]), string.Join(", ", found));
    }

    [Fact]
    public void Flows_WhenThereAreMany_AreTheOpenedOneAndTheOnesTheWordsSpeakOf()
    {
        var flows = Enumerable.Range(1, 12).ToDictionary(number => $"flow_{number}", number => BuilderSamples.Flow(number == 7 ? "Pulizie dopo la partenza" : $"Promemoria {number}", new AgentFlowDefinition()));

        var found = Near.Flows(flows, "cambia chi fa le pulizie", flows["flow_3"].Flow.Id);

        Assert.Equal("flow_3", found[0]);
        Assert.Contains("flow_7", found);
        Assert.True(found.Count < flows.Count);
    }
}
