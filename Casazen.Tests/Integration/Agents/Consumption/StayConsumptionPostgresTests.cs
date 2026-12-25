using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Postgres;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents.Consumption;

using PersonReply = Casazen.Tests.Integration.Agents.Stays.PersonReply;

/// <summary>What the flows about stays and guests spend at the AI, reading of the messages included.</summary>
[Collection(StaySimulations.Name)]
public sealed class StayConsumptionPostgresTests(StaySimulationFactory factory, ITestOutputHelper output)
{
    [PostgresTheory]
    [InlineData("Buongiorno, possiamo restare una notte in più?", false, 1, 1_200)]
    [InlineData("Buongiorno, possiamo restare una notte in più?", true, 4, 9_100)]
    [InlineData("Buongiorno, qual è la password del wifi?", false, 1, 1_200)]
    public async Task OneMoreNight_StaysWithinItsCeiling(string message, bool inOwnWords, int calls, long tokens)
    {
        await InAWorldAsync($"una notte in più{InBrackets(inOwnWords)}: {message}", calls, tokens, async world =>
        {
            await world.AddGuestStayAsync();
            await PublishAsync(world, OneMoreNight.Key, inOwnWords);
            await world.GuestWritesAsync(message);
        });
    }

    [PostgresTheory]
    [InlineData("Buongiorno, qual è la password del wifi?", 2, 6_750)]
    [InlineData("Grazie mille!", 1, 5_300)]
    public async Task GuestAnswer_StaysWithinItsCeiling(string message, int calls, long tokens)
    {
        await InAWorldAsync($"risposta a un ospite: {message}", calls, tokens, async world =>
        {
            await world.AddGuestStayAsync();
            await world.WriteGuideAsync(new() { Wifi = "Rete CasaLimone, password limone2026" });
            await world.PublishAsync(SpecialistFlows.AnswersGuests);
            await world.GuestWritesAsync(message);
        });
    }

    [PostgresTheory]
    [InlineData(false, 5, 17_100)]
    [InlineData(true, 13, 45_000)]
    public Task HouseGuide_StaysWithinItsCeiling(bool inOwnWords, int calls, long tokens) => InAWorldAsync($"guida della casa{InBrackets(inOwnWords)}", calls, tokens, async world =>
    {
        await PublishAsync(world, HouseGuideByQuestions.Key, inOwnWords);
        world.Person = question => PersonReply.Says($"{GuideCases.Usual[GuidePolicy.SectionOf(question)]}.");
        await world.StartAsync(AgentSubjectTypes.Property, world.HouseId);
    });

    [PostgresFact]
    public Task NewBooking_StaysWithinItsCeiling() => InAWorldAsync("nuova prenotazione, detta tutta insieme", 4, 26_300, async world =>
    {
        var request = $"Crea una prenotazione a nome di Luca La Rocca. Casa Limone, dal {world.Date(10)} al {world.Date(13)}, 2 adulti, prenotazione diretta.";
        await world.PublishAsync(SpecialistFlows.WorksUntil(AgentSpecialistKeys.Bookings, request, BookingCreatedCheck.Name));
        world.Person = question => question.Code == BookingsCreateTool.Name ? PersonReply.Yes
            : question.Text.Contains("mail", StringComparison.OrdinalIgnoreCase) ? PersonReply.Says(world.GuestEmail) : PersonReply.Says("Va bene.");
        await world.StartAsync(AgentSubjectTypes.Organization, world.OrgId);
    });

    private static string InBrackets(bool inOwnWords) => inOwnWords ? " (testo della persona)" : string.Empty;

    private static Task PublishAsync(StaySimulation world, string template, bool inOwnWords) =>
        inOwnWords ? world.PublishTemplateInOwnWordsAsync(template) : world.PublishTemplateAsync(template);

    private async Task InAWorldAsync(string name, int calls, long tokens, Func<StaySimulation, Task> happens)
    {
        var world = new StaySimulation(factory);
        await world.BeginAsync(ProviderFault.None);
        try
        {
            await happens(world);
            await world.LiveAsync();

            output.WriteLine(await world.HistoryAsync());
            Assert.All(await world.RunsAsync(), run => Assert.True(run.Status is AgentRunStatus.Done or AgentRunStatus.Cancelled, $"{run.Status} {run.StatusCode}"));
            factory.Meter.Of(name, world.OrgId).StaysWithin(calls, tokens, output);
        }
        finally
        {
            await world.EndAsync();
        }
    }
}
