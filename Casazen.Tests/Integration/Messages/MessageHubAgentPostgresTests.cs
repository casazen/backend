using System.Data.Common;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Messages;

/// <summary>«Messaggi» says which agent answered the guest, after the real tools wrote and as the pages read it.</summary>
[Collection(StaySimulations.Name)]
public sealed class MessageHubAgentPostgresTests(StaySimulationFactory factory)
{
    private const string Parking = "C’è un parcheggio?";
    private const string Courtyard = "Il parcheggio è nel cortile, davanti alla porta.";
    private const string Road = "Dalla stazione prendete il viale a destra.";
    private const string Welcome = "Vi aspettiamo.";

    [PostgresFact]
    public async Task Thread_AnswerOfAnAgent_SaysWhichAgentAndWhichRun_AndThePersonsDoesNot()
    {
        var world = await AnsweredAsync();
        try
        {
            world.Wait(TimeSpan.FromMinutes(1));
            await world.HostWritesAsync(Welcome);
            var run = Assert.Single(await world.RunsAsync());

            var messages = await MessagesAsync(world);

            var agent = AgentOf(messages, Courtyard);
            Assert.Equal(("Ospiti", run.Id), (agent.GetProperty("name").GetString(), agent.GetProperty("runId").GetGuid()));
            Assert.Equal(JsonValueKind.Null, AgentOf(messages, Parking).ValueKind);
            Assert.Equal(JsonValueKind.Null, AgentOf(messages, Welcome).ValueKind);
        }
        finally
        {
            await world.EndAsync();
        }
    }

    [PostgresFact]
    public async Task Thread_AnswersOfTwoRuns_ReadsTheRunsOnce()
    {
        var world = await AnsweredAsync();
        try
        {
            world.Wait(TimeSpan.FromMinutes(1));
            await world.GuestWritesAsync("Come arriviamo alla casa?");
            await world.LiveAsync();
            var runs = await world.RunsAsync();
            var reads = new RunReads();

            var thread = await world.InOrgAsync(async services =>
            {
                var watched = new DbContextOptionsBuilder<AppDbContext>(services.GetRequiredService<DbContextOptions<AppDbContext>>()).AddInterceptors(reads).Options;
                await using var db = ActivatorUtilities.CreateInstance<AppDbContext>(services, watched);
                return await ActivatorUtilities.CreateInstance<MessageHubService>(services, db).GetThreadAsync(new HostScope(world.OrgId), MessageThreadKey.ForDirect(world.StayId), includeAmounts: false);
            });

            Assert.Equal(2, runs.Count);
            Assert.Equal(
                [new MessageHubAgent("Ospiti", runs[0].Id), new MessageHubAgent("Ospiti", runs[1].Id)],
                thread.Messages.Where(message => message.Agent is not null).Select(message => message.Agent!));
            Assert.Equal((1, 1), (reads.Runs, reads.Steps));
        }
        finally
        {
            await world.EndAsync();
        }
    }

    [PostgresFact]
    public async Task Thread_MessageOfARunOfAnotherOrganization_NamesNobody()
    {
        var theirs = await AnsweredAsync();
        var world = new StaySimulation(factory);
        try
        {
            var run = Assert.Single(await theirs.RunsAsync());
            await world.BeginAsync(ProviderFault.None);
            await world.AddGuestStayAsync();
            await world.GuestWritesAsync(Parking);
            world.Wait(TimeSpan.FromMinutes(1));
            await world.HostWritesAsync(Welcome);
            await factory.WithDbAsync(db => db.GuestMessages.IgnoreQueryFilters().Where(message => message.OrgId == world.OrgId)
                .ExecuteUpdateAsync(set => set.SetProperty(message => message.AgentRunId, run.Id)));

            Assert.Equal(JsonValueKind.Null, AgentOf(await MessagesAsync(world), Welcome).ValueKind);
            Assert.Equal(JsonValueKind.Object, AgentOf(await MessagesAsync(theirs), Courtyard).ValueKind);
        }
        finally
        {
            await theirs.EndAsync();
        }
    }

    private async Task<StaySimulation> AnsweredAsync()
    {
        var world = new StaySimulation(factory);
        await world.BeginAsync(ProviderFault.None);
        await world.AddGuestStayAsync();
        await world.WriteGuideAsync(new() { Arrival = Road, Parking = Courtyard });
        await world.PublishAsync(SpecialistFlows.AnswersGuests);
        await world.GuestWritesAsync(Parking);
        await world.LiveAsync();
        return world;
    }

    private async Task<List<JsonElement>> MessagesAsync(StaySimulation world)
    {
        using var host = factory.CreateAuthenticatedClient(world.OwnerId, "PropertyOwner,PropertyManager");
        var response = await host.GetAsync($"/api/messages/threads/direct:{world.StayId}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        using var thread = JsonDocument.Parse(text);
        return [.. thread.RootElement.GetProperty("messages").EnumerateArray().Select(message => message.Clone())];
    }

    private static JsonElement AgentOf(List<JsonElement> messages, string text) =>
        Assert.Single(messages, message => message.GetProperty("text").GetString() == text).GetProperty("agent");

    private sealed class RunReads : DbCommandInterceptor
    {
        private int _runs;
        private int _steps;

        public int Runs => _runs;

        public int Steps => _steps;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"AgentRuns\"", StringComparison.Ordinal))
                Interlocked.Increment(ref _runs);
            if (command.CommandText.Contains("\"AgentSteps\"", StringComparison.Ordinal))
                Interlocked.Increment(ref _steps);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
