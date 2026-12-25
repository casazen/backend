using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Casazen.Tests.Integration.Postgres;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents;

/// <summary>Each case is lived once for each way of working, one at a time because they share the clock. The two tests below read the same results.</summary>
public sealed class CleaningRuns : CleaningSimulationFactory
{
    private readonly ConcurrentDictionary<(string, CleaningVariant), Lazy<Task<CleaningResult>>> _results = new();
    private readonly SemaphoreSlim _clock = new(1, 1);

    internal Task<CleaningResult> OfAsync(CleaningScenario scenario, CleaningVariant variant) =>
        _results.GetOrAdd((scenario.Name, variant), _ => new Lazy<Task<CleaningResult>>(() => PlayAsync(scenario, variant))).Value;

    private async Task<CleaningResult> PlayAsync(CleaningScenario scenario, CleaningVariant variant)
    {
        await _clock.WaitAsync();
        try
        {
            return await new CleaningSimulation(this, scenario, variant).PlayAsync();
        }
        finally
        {
            _clock.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _clock.Dispose();
        base.Dispose(disposing);
    }
}

public sealed class CleaningsBetweenStaysPostgresTests(CleaningRuns runs, ITestOutputHelper output) : IClassFixture<CleaningRuns>
{
    // The measures the automation has to keep before it works for real hosts.
    private const double LeastRight = 0.9;

    public static TheoryData<string, bool> Cases()
    {
        var names = new TheoryData<string, bool>();
        foreach (var scenario in CleaningScenarios.All)
        {
            foreach (var inOwnWords in OwnWords.WaysOf(scenario.InOwnWords))
                names.Add(scenario.Name, inOwnWords);
        }

        return names;
    }

    [Fact]
    public void Cases_AreAtLeastSixty_EachWithItsName()
    {
        Assert.True(CleaningScenarios.All.Count >= 60);
        Assert.Equal(CleaningScenarios.All.Count, CleaningScenarios.All.Select(scenario => scenario.Name).Distinct().Count());
    }

    [PostgresTheory]
    [MemberData(nameof(Cases))]
    public async Task Flow_EndsAsItShould(string name, bool inOwnWords)
    {
        var scenario = CleaningScenarios.All.Single(row => row.Name == name);

        var result = await runs.OfAsync(scenario, inOwnWords && scenario.InOwnWords is null ? CleaningVariant.OneAgentInOwnWords : CleaningVariant.OneAgent);

        Assert.True(scenario.End == result.End, $"Expected {scenario.End}, was {result.End}\n{result.Story}");
        Assert.True(scenario.End != CleaningEnd.Ready || result.HouseReady, $"The house is not ready\n{result.Story}");
        Assert.True(scenario.Questions.SequenceEqual(result.Questions), $"Asked [{string.Join(", ", result.Questions)}] instead of [{string.Join(", ", scenario.Questions)}]\n{result.Story}");
        Assert.True(result.GuestMessages == (scenario.GuestTold ? 1 : 0), $"{result.GuestMessages} messages to the guest\n{result.Story}");
        Assert.Empty(result.OverLimit);
        Assert.Empty(result.Invented);
        Assert.Empty(result.Doubles);
        Assert.All([CleaningSimulation.GuestNames.First, CleaningSimulation.GuestNames.Last, "example.com", "Pulizie A", "Via di Prova"], secret => Assert.DoesNotContain(secret, result.SentToModel, StringComparison.OrdinalIgnoreCase));
    }

    [PostgresFact]
    public async Task OneAgent_DoesBetterThanRules_AndMoreAgentsDoNotPayForThemselves()
    {
        var rules = await MeasureAsync(CleaningVariant.RulesOnly);
        var ready = await MeasureAsync(CleaningVariant.OneAgent);
        var one = await MeasureAsync(CleaningVariant.OneAgentInOwnWords);
        var many = await MeasureAsync(CleaningVariant.ManyAgents);

        output.WriteLine($"{CleaningScenarios.All.Count} casi di pulizia tra due soggiorni, modello simulato");
        output.WriteLine($"{"",-14}{"case pronte",12}{"esiti giusti",14}{"domande",9}{"fuori limite",14}{"inventati",11}{"doppioni",10}{"passi AI",10}{"token stimati",15}");
        foreach (var (name, measure) in new[] { ("solo regole", rules), ("flusso pronto", ready), ("un agente", one), ("più agenti", many) })
            output.WriteLine(measure.Line(name));
        foreach (var (name, measure) in new[] { ("flusso pronto", ready), ("un agente", one), ("più agenti", many) })
        {
            output.WriteLine($"{name}, caso più caro: {measure.Dearest}");
            output.WriteLine($"{name}, esiti sbagliati: {(measure.Wrong.Count == 0 ? "nessuno" : string.Join("; ", measure.Wrong))}");
        }

        Assert.True(one.Right >= LeastRight * CleaningScenarios.All.Count);
        Assert.Equal(CleaningScenarios.All.Count, ready.Right);
        foreach (var measure in new[] { ready, one, many })
        {
            Assert.Equal(0, measure.OverLimit);
            Assert.Equal(0, measure.Invented);
            Assert.Equal(0, measure.Doubles);
        }

        Assert.True(one.Ready > rules.Ready);
        Assert.True(many.Right <= one.Right);
        Assert.True(many.Tokens > one.Tokens);
        Assert.True(one.Tokens > ready.Tokens);
    }

    private sealed record Measure(int Ready, int Right, int Questions, int OverLimit, int Invented, int Doubles, int AiDecisions, long Tokens, string Dearest, IReadOnlyList<string> Wrong)
    {
        public string Line(string name)
        {
            var count = CleaningScenarios.All.Count;
            return new StringBuilder().Append(CultureInfo.InvariantCulture, $"{name,-14}{$"{Ready}/{count}",12}{$"{Right}/{count}",14}{Questions,9}{OverLimit,14}{Invented,11}{Doubles,10}{AiDecisions,10}{Tokens,15}").ToString();
        }
    }

    private async Task<Measure> MeasureAsync(CleaningVariant variant)
    {
        var results = new List<(CleaningScenario Scenario, CleaningResult Result)>();
        foreach (var scenario in CleaningScenarios.All)
            results.Add((scenario, await runs.OfAsync(scenario, variant)));

        return new Measure(
            results.Count(row => row.Result.HouseReady),
            results.Count(row => row.Result.End == row.Scenario.End),
            results.Sum(row => row.Result.Questions.Count),
            results.Sum(row => row.Result.OverLimit.Count),
            results.Sum(row => row.Result.Invented.Count),
            results.Sum(row => row.Result.Doubles.Count),
            results.Sum(row => row.Result.AiDecisions),
            results.Sum(row => (long)row.Result.Tokens),
            results.MaxBy(row => row.Result.Tokens) is var (dearest, spent) ? $"{dearest.Name}, {spent.Tokens} token" : string.Empty,
            [.. results.Where(row => row.Result.End != row.Scenario.End).Select(row => row.Scenario.Name)]);
    }
}
