using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>A person asks for a new booking or for a list. The bookings of the end are read from the database: price, contacts and nights are those of CasaZen and of the person.</summary>
[Collection(StaySimulations.Name)]
public sealed partial class NewStayPostgresTests(StaySimulationFactory factory)
{
    public static TheoryData<string> Cases() => new(NewStayCases.All.Select(row => row.Name));

    [Fact]
    public void Cases_AreAtLeastThirty_EachWithItsName()
    {
        Assert.True(NewStayCases.All.Count >= 30);
        Assert.Equal(NewStayCases.All.Count, NewStayCases.All.Select(row => row.Name).Distinct().Count());
    }

    [PostgresTheory]
    [MemberData(nameof(Cases))]
    public async Task Request_EndsAsItShould(string name)
    {
        var row = NewStayCases.All.Single(candidate => candidate.Name == name);
        var world = new StaySimulation(factory);
        await world.BeginAsync(row.Fault, row.House);
        try
        {
            if (row.Before is { } before)
                await before(world);
            await world.PublishAsync(PreparesBookings(Filled(world, row.Request), row.Found is null));
            var there = (await world.StaysAsync()).Select(stay => stay.Id).ToHashSet();
            var dialog = new Queue<Exchange>(row.Dialog);
            world.Person = question =>
            {
                var reply = row.Always is { } always ? always(FieldOf(question)) : dialog.TryDequeue(out var next) && next.Field == FieldOf(question) ? next.Reply : null;
                return reply is { Words: { } words } ? reply with { Words = Filled(world, words) } : reply;
            };

            await world.StartAsync(AgentSubjectTypes.Organization, world.OrgId);
            await world.LiveAsync();

            await CheckAsync(row, world, there);
        }
        finally
        {
            await world.EndAsync();
        }
    }

    private static async Task CheckAsync(NewStayCase row, StaySimulation world, HashSet<Guid> there)
    {
        var story = await world.HistoryAsync();
        void Same<T>(T expected, T actual, string what) => Assert.True(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected {expected}, was {actual}\n{story}");

        if (row.Always is null)
            Same(string.Join(", ", row.Dialog.Select(exchange => exchange.Field)), string.Join(", ", world.Questions.Select(FieldOf)), "questions");

        // The stays another guest takes in the meantime are those of the case, not of the agent.
        var made = (await world.StaysAsync()).Where(stay => !there.Contains(stay.Id) && stay.Guest.LastName != "Ospite").ToList();
        Same(row.Made is null ? 0 : 1, made.Count, "bookings made");
        if (row.Made is { } wanted)
        {
            var stay = made[0];
            Same((world.Day(wanted.From), world.Day(wanted.To)), (DateOnly.FromDateTime(stay.CheckInDate), DateOnly.FromDateTime(stay.CheckOutDate)), "nights");
            Same(wanted.House, await world.HouseNameAsync(stay.PropertyId), "house");
            Same(wanted.Guests, stay.NumberOfGuests, "guests");
            Same((wanted.FirstName, wanted.LastName), (stay.Guest.FirstName, stay.Guest.LastName), "name");
            Same(world.GuestEmail, stay.Guest.Email, "e-mail");
            Same(wanted.Total ?? await world.PriceOfAsync(stay, wanted.Ages), stay.TotalPrice, "price");
            if (wanted.Phone is { } phone)
                Same(phone, stay.Guest.PhoneNumber, "phone");
            if (wanted.Portal is { } portal)
                Same(portal, stay.Source, "channel");
        }

        if (row.Found is { } found)
        {
            // How many they are is what the last answer says, and it read it from the tool: the step of a tool keeps the page, not the bookings.
            var steps = await world.StepsAsync();
            Assert.Contains(FilledForPage(world, row.Page!), steps.Single(step => step.Tool == BookingsListTool.Name).EvidenceJson, StringComparison.OrdinalIgnoreCase);
            Assert.True(steps[^1].OutputJson?.Contains($"Sono {found} prenotazioni.", StringComparison.Ordinal), $"bookings found: expected {found}\n{story}");
        }

        var run = (await world.RunsAsync())[^1];
        Same(row.End, run.Status, "end");
        if (row.EndCode is { } code)
            Same(code, run.StatusCode, "why it ended");
        world.NothingPersonalWasSent();
    }

    private static string FieldOf(PersonQuestion question) => question.Code != AgentReasons.AiAsksPerson
        ? question.Code
        : NewStayPolicy.Questions.Single(asked => question.Text.Contains(asked.Value, StringComparison.Ordinal)).Key;

    private static string Filled(StaySimulation world, string text) => Day().Replace(
        text.Replace("{email}", world.GuestEmail, StringComparison.Ordinal).Replace("{phone}", StaySimulation.GuestPhone, StringComparison.Ordinal),
        day => world.Date(int.Parse(day.Groups[1].Value, CultureInfo.InvariantCulture)));

    private static string FilledForPage(StaySimulation world, string text) =>
        Day().Replace(text, day => world.Day(int.Parse(day.Groups[1].Value, CultureInfo.InvariantCulture)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    // The specialist as the catalog gives it to anybody who builds a flow, with all its tools.
    private static AgentFlowDefinition PreparesBookings(string request, bool makesOne)
    {
        var specialist = AgentSpecialistCatalog.Find(AgentSpecialistKeys.Bookings)!;
        var work = new AgentFlowStep { Key = "lavora", Kind = AgentStepKind.Agent, AgentName = "Prenotazioni", Message = request, Skills = specialist.Skills, Tools = specialist.Tools };
        var control = new AgentFlowStep { Key = "creata", Kind = AgentStepKind.Check, After = ["lavora"], Input = [BookingCreatedCheck.Name], OnReject = new AgentFlowReject("lavora", 1) };
        return new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal { Text = "La richiesta è fatta.", Checks = [AgentFlowPlanner.StepsCompletedCheck] },
            Steps = makesOne ? [work, control] : [work],
            Loop = new AgentFlowLoop { Kind = "interactive", MaxAiDecisions = 20, MaxRevisions = 1, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.HandOver },
            Limits = new AgentFlowLimits { MaxSteps = 50, MaxTokens = AgentFlowDefinitionValidator.HighestTokenLimit },
            Ask = [AgentReasons.ToolAmountOverLimit],
        };
    }

    [GeneratedRegex(@"\{(-?\d+)\}")]
    private static partial Regex Day();
}
