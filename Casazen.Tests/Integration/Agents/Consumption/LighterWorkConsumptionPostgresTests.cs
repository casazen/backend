using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents.Consumption;

public sealed class LighterWorkFactory : CleaningSimulationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new[] { FeatureFlags.AgentImprovement, FeatureFlags.AgentDistillation }.ToDictionary(flag => $"Features:{flag}", _ => (string?)"true")));
    }
}

/// <summary>The cleaning between two stays with a task written by the person, so no ready rule applies: first with the AI, then with what the finished cases have taught.</summary>
public sealed class LighterWorkConsumptionPostgresTests(LighterWorkFactory factory, ITestOutputHelper output) : IClassFixture<LighterWorkFactory>
{
    private const int DaysBetween = 10;
    private const int Learned = 6;

    [PostgresFact]
    public async Task Cleaning_AfterSixEqualCases_TheCodeDoesItWithoutTheAi()
    {
        var world = await LearnAsync("risponde subito");
        var before = factory.Meter.Of("prima", world.OrgId);
        var perCase = before.Total / Learned;
        output.WriteLine($"Prima: {before.Calls.Count} chiamate, {perCase} token a caso");

        var candidate = await NightAsync(world);
        output.WriteLine($"{candidate?.Status} {candidate?.ResultsJson}");
        Assert.Equal(AgentCandidateStatus.Proposed, candidate!.Status);
        var saving = AgentImprovementResults.FromStored(candidate.ResultsJson).Saving!;
        Assert.True(saving.Ends);
        Assert.True(saving.After < saving.Before / 2, $"{saving.Before} -> {saving.After}");
        var trial = factory.Meter.Of("prova", world.OrgId).Total - before.Total;
        Assert.Equal(0, trial);

        await world.InOrgAsync(services => services.GetRequiredService<IAgentImprovements>().AcceptAsync(world.OrgId, world.OwnerId, candidate.Id, CancellationToken.None));
        var start = factory.Meter.Of("dopo", world.OrgId);
        var played = await world.PlayAgainAsync((Learned + 1) * DaysBetween);

        Assert.Equal(CleaningEnd.Ready, played.End);
        Assert.DoesNotContain("two open requests for one stay", played.Doubles);
        Assert.Equal(1, played.GuestMessages);
        var after = factory.Meter.Of("dopo", world.OrgId);
        output.WriteLine($"Dopo: {after.Calls.Count - start.Calls.Count} chiamate, {after.Total - start.Total} token; prima {perCase}");
        Assert.InRange(perCase, 8_000, 11_700);
        Assert.InRange(after.Calls.Count - start.Calls.Count, 0, 0);
    }

    [PostgresFact]
    public async Task Cleaning_SomethingNeverSeen_TheAiWorksAsBefore()
    {
        var world = await LearnAsync("risponde subito");
        var candidate = await NightAsync(world);
        await world.InOrgAsync(services => services.GetRequiredService<IAgentImprovements>().AcceptAsync(world.OrgId, world.OwnerId, candidate!.Id, CancellationToken.None));
        await world.InOrgAsync(async services => await services.GetRequiredService<AppDbContext>().PropertyCleaningSetups.Where(row => row.OrgId == world.OrgId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.PriceCents, row => row.PriceCents + 100)));
        var start = factory.Meter.Of("diverso", world.OrgId);

        var played = await world.PlayAgainAsync((Learned + 1) * DaysBetween);

        Assert.Equal(CleaningEnd.Ready, played.End);
        Assert.DoesNotContain("two open requests for one stay", played.Doubles);
        Assert.Equal(1, played.GuestMessages);
        var after = factory.Meter.Of("diverso", world.OrgId);
        output.WriteLine($"Caso diverso: {after.Calls.Count - start.Calls.Count} chiamate, {after.Total - start.Total} token");
        Assert.InRange(after.Total - start.Total, 1, 11_700);
        Assert.True(after.Calls.Count - start.Calls.Count > 1);
    }

    private async Task<CleaningSimulation> LearnAsync(string name)
    {
        var world = new CleaningSimulation(factory, CleaningScenarios.All.Single(row => row.Name == name), CleaningVariant.OneAgentInOwnWords);
        Assert.Equal(CleaningEnd.Ready, (await world.PlayAsync()).End);
        for (var i = 1; i < Learned; i++)
            Assert.Equal(CleaningEnd.Ready, (await world.PlayAgainAsync(i * DaysBetween)).End);
        return world;
    }

    private static Task<AgentCandidate?> NightAsync(CleaningSimulation world) => world.InOrgAsync(async services =>
    {
        await services.GetRequiredService<AgentImprovementJob>().ImproveAsync(world.OrgId, CancellationToken.None);
        return await services.GetRequiredService<AppDbContext>().AgentCandidates.AsNoTracking().OrderByDescending(row => row.CreatedAt).FirstOrDefaultAsync(row => row.OrgId == world.OrgId);
    });
}
