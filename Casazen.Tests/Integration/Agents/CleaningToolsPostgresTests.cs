using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Cleaning;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>Each tool against the real services, through the runner every flow goes through.</summary>
public sealed class CleaningToolsPostgresTests(CleaningSimulationFactory factory) : IClassFixture<CleaningSimulationFactory>
{
    private static readonly string[] Reading =
    [
        "bookings.search", "bookings.arrivals", "bookings.get", "properties.list", "properties.get", "calendar.availability", "supplier.requests", "activities.list", "guests.requests",
        "cleaning.find_window", "cleaning.status", "cleaning.proof",
    ];

    public static TheoryData<string> ReadingTools() => [.. Reading];

    [PostgresTheory]
    [MemberData(nameof(ReadingTools))]
    public async Task Reading_AnswersWithIdentifiers_AndNeverWithPeople(string tool)
    {
        var world = await WorldAsync(new CleaningScenario("lettura", CleaningEnd.Ready) { Before = world => world.HostAsksAsync('A') });

        var result = await RunAsync(world, tool, InputOf(world, tool));

        Assert.Equal((AgentStepOutcome.Ok, AgentReasons.Done), (result.Outcome, result.ReasonCode));
        ToolOutline.AssertHolds(factory.Services.GetRequiredService<IAgentToolCatalog>().Find(tool)!.Descriptor, result.Output!.Value);
        var text = result.Output!.Value.GetRawText();
        Assert.All([CleaningSimulation.GuestNames.First, CleaningSimulation.GuestNames.Last, "example.com", "Pulizie A", "Via di Prova"], secret => Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase));
    }

    [PostgresTheory]
    [MemberData(nameof(ReadingTools))]
    public async Task Reading_AboutAnotherOrg_FindsNothing(string tool)
    {
        var theirs = await WorldAsync(new CleaningScenario("altri", CleaningEnd.Ready) { Before = world => world.HostAsksAsync('A') });
        var mine = await WorldAsync(new CleaningScenario("miei", CleaningEnd.Ready));

        var result = await RunAsync(mine, tool, InputOf(theirs, tool));

        var text = result.Output?.GetRawText() ?? string.Empty;
        Assert.All([theirs.BookingId, theirs.PropertyId, theirs.SupplierOf('A')], id => Assert.DoesNotContain(id.ToString(), text, StringComparison.OrdinalIgnoreCase));
        if (Requires(mine, tool))
            Assert.Equal(AgentStepOutcome.Rejected, result.Outcome);
    }

    [PostgresTheory]
    [InlineData("bookings.search", "bookings")]
    [InlineData("bookings.arrivals", "arrivals")]
    [InlineData("properties.list", "properties")]
    [InlineData("calendar.availability", "properties")]
    [InlineData("supplier.requests", "requests")]
    [InlineData("guests.requests", "extras")]
    public async Task Reading_OfAFlowForOtherHouses_LeavesThisOneOut(string tool, string list)
    {
        var world = await WorldAsync(new CleaningScenario("altra casa", CleaningEnd.Ready) { Before = world => world.HostAsksAsync('A') });
        await world.FillAgendaAsync('B', new Moment(3, 9));
        var other = await InDbAsync(world, db => db.Properties.Where(row => row.OrgId == world.OrgId && row.Id != world.PropertyId).Select(row => row.Id).SingleAsync());

        var result = await RunAsync(world, tool, new { }, limits => limits with { PropertyIds = [other] }, dates: tool == "calendar.availability");

        Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
        Assert.Equal(JsonValueKind.Array, result.Output!.Value.GetProperty(list).ValueKind);
        Assert.DoesNotContain(world.PropertyId.ToString(), result.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Arrivals_SayTheHourAndTheBedsToPrepare()
    {
        var world = await WorldAsync(new CleaningScenario("letti", CleaningEnd.Ready));
        await world.ArriveEarlierAsync(new TimeOnly(13, 0));
        await InDbAsync(world, async db =>
        {
            db.PropertyRooms.Add(new PropertyRoom
            {
                OrgId = world.OrgId,
                PropertyId = world.PropertyId,
                Type = PropertyRoomType.Bedroom,
                BedsJson = RoomBeds.Serialize([new RoomBed(BedType.Double, 1), new RoomBed(BedType.SofaBed, 1)]),
            });
            return await db.SaveChangesAsync();
        });

        var result = await RunAsync(world, "bookings.arrivals", new { days = 7 });

        var arrival = Assert.Single(result.Output!.Value.GetProperty("arrivals").EnumerateArray());
        Assert.Equal(world.NextBookingId, arrival.GetProperty("booking").GetProperty("bookingId").GetGuid());
        Assert.Equal("13:00", arrival.GetProperty("enterFrom").GetString());
        var bed = Assert.Single(arrival.GetProperty("bedsToPrepare").EnumerateArray());
        Assert.Equal(("double", 1), (bed.GetProperty("type").GetString(), bed.GetProperty("count").GetInt32()));
    }

    [PostgresFact]
    public async Task Calendar_ShowsWhatIsTakenAndWhatIsFree()
    {
        var world = await WorldAsync(new CleaningScenario("calendario", CleaningEnd.Ready) { NextArrival = 2 });
        var first = factory.CheckOutDay;

        var result = await RunAsync(world, "calendar.availability", new { from = first.AddDays(-5), to = first.AddDays(10) });

        var house = Assert.Single(result.Output!.Value.GetProperty("properties").EnumerateArray());
        Assert.Equal([world.BookingId, world.NextBookingId!.Value], house.GetProperty("taken").EnumerateArray().Select(item => item.GetProperty("bookingId").GetGuid()));
        Assert.Equal(
            [(first, first.AddDays(2)), (first.AddDays(6), first.AddDays(10))],
            house.GetProperty("free").EnumerateArray().Select(item => (DateOnly.Parse(item.GetProperty("from").GetString()!), DateOnly.Parse(item.GetProperty("to").GetString()!))));
    }

    [PostgresFact]
    public async Task Request_SameKeyTwice_IsOneRequest()
    {
        var world = await WorldAsync(new CleaningScenario("due volte", CleaningEnd.Ready));
        var input = new { bookingId = world.BookingId, supplierId = world.SupplierOf('A') };

        var first = await RunAsync(world, SupplierRequestTool.Name, input, key: "same");
        var second = await RunAsync(world, SupplierRequestTool.Name, input, key: "same");
        var again = await RunAsync(world, SupplierRequestTool.Name, input, key: "another");

        Assert.Equal(CleaningToolCodes.Requested, first.ReasonCode);
        Assert.Equal(first.Output!.Value.GetRawText(), second.Output!.Value.GetRawText());
        Assert.Equal((AgentStepOutcome.Ok, CleaningToolCodes.AlreadyRequested), (again.Outcome, again.ReasonCode));
        var request = Assert.Single(await RequestsAsync(world));
        Assert.Equal((ServiceRequestStatus.Richiesto, 5000), (request.Status, request.EstimatedAmountCents ?? request.QuotedAmountCents));
    }

    // With no price agreed, the supplier writes its own and does not take the job at a price nobody saw.
    [PostgresFact]
    public async Task Request_WithNoPriceAgreed_AsksForOne()
    {
        var world = await WorldAsync(new CleaningScenario("senza prezzo", CleaningEnd.Ready));

        var result = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('B') });

        Assert.Equal((AgentStepOutcome.Ok, CleaningToolCodes.PriceAsked), (result.Outcome, result.ReasonCode));
        var request = Assert.Single(await RequestsAsync(world));
        Assert.Equal((ServiceRequestKind.Quote, null), (request.Kind, request.QuotedAmountCents));
    }

    [PostgresFact]
    public async Task Request_OverTheLimit_AsksThePersonAndWritesNothing()
    {
        var world = await WorldAsync(new CleaningScenario("oltre", CleaningEnd.Ready) { AgreedPrice = 75 });

        var result = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('A') });

        Assert.Equal((AgentStepOutcome.NeedsConfirmation, AgentReasons.ToolAmountOverLimit), (result.Outcome, result.Confirmation?.Code));
        Assert.Equal(75, result.Confirmation!.Amount);
        Assert.Empty(await RequestsAsync(world));
    }

    [PostgresTheory]
    [InlineData(75)]
    [InlineData(50)]
    public async Task Request_ToASupplierPaidWithTheCard_SaysSoAlsoOverTheLimit(int price)
    {
        var world = await WorldAsync(new CleaningScenario("carta", CleaningEnd.Ready) { AgreedPrice = price, A = new(SupplierAnswer.Accepts) { FromMarketplace = true } });
        var total = world.WithGuarantee(price);

        var result = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('A') });

        Assert.Equal((AgentStepOutcome.NeedsConfirmation, CleaningToolCodes.ChargesCard), (result.Outcome, result.Confirmation?.Code));
        Assert.Equal((total, total > 60), (result.Confirmation!.Amount, result.Confirmation.Facts.ContainsKey("limit")));
        Assert.Empty(await RequestsAsync(world));
    }

    [PostgresTheory]
    [InlineData(AgentAutonomy.Ask, AgentStepOutcome.NeedsConfirmation)]
    [InlineData(AgentAutonomy.TestOnly, AgentStepOutcome.Ok)]
    public async Task Request_WithoutTheAutonomyToAct_WritesNothing(AgentAutonomy autonomy, AgentStepOutcome expected)
    {
        var world = await WorldAsync(new CleaningScenario("autonomia", CleaningEnd.Ready));

        var result = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('A') }, limits => limits with { Autonomy = autonomy });

        Assert.Equal(expected, result.Outcome);
        Assert.Empty(await RequestsAsync(world));
    }

    [PostgresFact]
    public async Task Request_SupplierNobodyKnows_OrHourOutsideTheWindow_IsRefused()
    {
        var world = await WorldAsync(new CleaningScenario("inventati", CleaningEnd.Ready));

        var stranger = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = Guid.NewGuid() });
        var tooLate = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('A'), start = HouseTime.Of(factory.At(0, 14), null) });

        Assert.Equal((AgentStepOutcome.Rejected, ServiceRequestErrorCodes.SupplierNotFound), (stranger.Outcome, stranger.ReasonCode));
        Assert.Equal((AgentStepOutcome.Rejected, CleaningToolCodes.OutsideWindow), (tooLate.Outcome, tooLate.ReasonCode));
        Assert.Empty(await RequestsAsync(world));
    }

    [PostgresFact]
    public async Task Writes_BeforeTheirMoment_AreRefused()
    {
        var world = await WorldAsync(new CleaningScenario("troppo presto", CleaningEnd.Ready) { Before = world => world.HostAsksAsync('A') });
        var stay = new { bookingId = world.BookingId };

        var remind = await RunAsync(world, SupplierRemindTool.Name, stay);
        var proof = await RunAsync(world, CleaningAskProofTool.Name, stay);
        var ready = await RunAsync(world, GuestHouseNoticeTool.Name, new { bookingId = world.BookingId, notice = "ready" });
        var late = await RunAsync(world, GuestHouseNoticeTool.Name, new { bookingId = world.BookingId, notice = "late" });
        var offer = await RunAsync(world, SupplierAcceptOfferTool.Name, new { bookingId = world.BookingId, amount = 50 });
        var second = await RunAsync(world, SupplierRequestTool.Name, new { bookingId = world.BookingId, supplierId = world.SupplierOf('B') });

        Assert.Equal(
            [ServiceRequestErrorCodes.RemindTooSoon, CleaningToolCodes.TooEarlyForProof, CleaningToolCodes.NotReady, CleaningToolCodes.NotLate, CleaningToolCodes.NoOffer, CleaningToolCodes.AnotherHasIt],
            new[] { remind, proof, ready, late, offer, second }.Select(result => result.ReasonCode));
        Assert.Single(await RequestsAsync(world));
    }

    // Photos that are missing and a list that is not complete are one thing to the tools: a job that is closed takes no more of either, and the house is not ready until a person
    // has said yes to it as it is.
    [PostgresTheory]
    [InlineData(false, CleaningCaseCodes.PhotosMissing)]
    [InlineData(true, CleaningCaseCodes.ListOpen)]
    public async Task AJobClosedWithoutAllItsProof_IsNotReady_AndNothingMoreIsAskedOfTheSupplier(bool withAList, string left)
    {
        var world = await WorldAsync(new CleaningScenario("prova non completa", CleaningEnd.LeftToPerson) { Before = world => world.HostAsksAsync('A') });
        await world.SupplierDoesTheJobAsync(withAList ? SupplierWork.ListNotComplete : SupplierWork.WithoutPhotos);
        var stay = new { bookingId = world.BookingId };

        // Asked by a person now: outside of a run the preview of a write is otherwise the trial of a flow, which looks at the stay before its departure.
        var status = (await RunAsync(world, "cleaning.status", stay)).Output!.Value;
        var proof = await RunAsync(world, CleaningAskProofTool.Name, stay, askedNow: true);
        var ready = await RunAsync(world, GuestHouseNoticeTool.Name, new { bookingId = world.BookingId, notice = "ready" }, askedNow: true);

        Assert.Equal(ServiceRequestStatus.Completato, Assert.Single(await RequestsAsync(world)).Status);
        Assert.Equal(
            (CleaningCaseCodes.Completed, left),
            (status.GetProperty("completed").GetProperty("code").GetString(), status.GetProperty("photos").GetProperty("code").GetString()));
        Assert.False(status.GetProperty("photos").GetProperty("ok").GetBoolean());
        Assert.Equal([left, CleaningToolCodes.NotReady], new[] { proof, ready }.Select(result => result.ReasonCode));
    }

    // The flow was published with this list: what changes later in a tool knows whom it touches.
    [PostgresFact]
    public async Task PublishedFlow_WritesTheToolsEachVersionDependsOn()
    {
        var world = await WorldAsync(new CleaningScenario("dipendenze", CleaningEnd.Ready));
        var view = await world.InOrgAsync(services => services.GetRequiredService<IAgentFlowService>().GetAsync(world.OrgId, world.OwnerId, world.FlowId, CancellationToken.None));
        var smaller = view.Definition with { Steps = [.. view.Definition.Steps.Select(step => step.Key == CleaningsBetweenStays.GuestStep ? step with { Tools = [GuestHouseNoticeTool.Name] } : step with { Tools = [.. step.Tools.Where(tool => tool != CleaningMoveTool.Name)] })] };

        await world.InOrgAsync(services => services.GetRequiredService<IAgentFlowService>().AddVersionAsync(
            world.OrgId, world.OwnerId, world.FlowId, new AgentVersionDraft(smaller, "Senza spostamenti", view.Version.Number), CancellationToken.None));

        var rows = await InDbAsync(world, db => db.AgentFlowDependencies.AsNoTracking().Where(row => row.FlowId == world.FlowId).ToListAsync());
        var byVersion = rows.GroupBy(row => row.FlowVersionId).ToDictionary(group => group.Key, group => group.Select(row => (row.FunctionName, row.FunctionVersion)).ToHashSet());
        Assert.Equal(2, byVersion.Count);
        var before = byVersion[view.Version.Id];
        var after = byVersion.Single(version => version.Key != view.Version.Id).Value;
        Assert.True(before.SetEquals(view.Definition.Steps.SelectMany(step => step.Tools).Distinct().Select(tool => (tool, 1))));
        Assert.Contains((CleaningMoveTool.Name, 1), before);
        Assert.DoesNotContain((CleaningMoveTool.Name, 1), after);
    }

    [PostgresTheory]
    [InlineData(-2)]
    [InlineData(6)]
    public async Task Trial_LivesTheCaseWithoutLeavingATrace(int day)
    {
        var world = await WorldAsync(new CleaningScenario("prova", CleaningEnd.Ready));
        factory.Clock.SetUtcNow(factory.At(day, 10));

        var trial = await world.InOrgAsync(services => services.GetRequiredService<IAgentTrialService>().TryAsync(world.OrgId, world.OwnerId, world.FlowId, world.BookingId, CancellationToken.None));

        var only = Assert.Single(trial.Cases);
        Assert.True(only.Outcome == AgentTrialOutcome.Ok, $"{only.Outcome} {only.ReasonCode} at {only.StepKey}: {string.Join(", ", only.Facts)}");
        Assert.Empty(await RequestsAsync(world));
        Assert.Equal(0, await InDbAsync(world, db => db.AgentToolExecutions.CountAsync(row => row.OrgId == world.OrgId)));
        Assert.Equal(0, await InDbAsync(world, db => db.AgentRuns.CountAsync(row => row.OrgId == world.OrgId)));
        Assert.Equal(0, await InDbAsync(world, db => db.GuestMessages.CountAsync(row => row.OrgId == world.OrgId)));
    }

    [PostgresFact]
    public async Task Trial_OfAFlowThatAlwaysAsks_SaysWhatItWouldAsk()
    {
        var world = await WorldAsync(new CleaningScenario("prova che chiede", CleaningEnd.Ready));
        await InDbAsync(world, db => db.AgentFlows.Where(flow => flow.Id == world.FlowId).ExecuteUpdateAsync(set => set.SetProperty(flow => flow.Autonomy, AgentAutonomy.Ask)));

        var trial = await world.InOrgAsync(services => services.GetRequiredService<IAgentTrialService>().TryAsync(world.OrgId, world.OwnerId, world.FlowId, world.BookingId, CancellationToken.None));

        var only = Assert.Single(trial.Cases);
        Assert.Equal((AgentTrialOutcome.Ask, SupplierRequestTool.Name), (only.Outcome, only.ReasonCode));
        Assert.Empty(await RequestsAsync(world));
    }

    private async Task<CleaningSimulation> WorldAsync(CleaningScenario scenario)
    {
        var world = new CleaningSimulation(factory, scenario, CleaningVariant.OneAgent);
        await world.PrepareAsync();
        return world;
    }

    private object InputOf(CleaningSimulation world, string tool) => tool switch
    {
        "calendar.availability" => new { from = factory.CheckOutDay.AddDays(-7), to = factory.CheckOutDay.AddDays(7), propertyIds = new[] { world.PropertyId } },
        "properties.get" => new { propertyId = world.PropertyId },
        "properties.list" => new { },
        "bookings.search" or "bookings.arrivals" or "supplier.requests" or "activities.list" or "guests.requests" => new { propertyId = world.PropertyId },
        _ => new { bookingId = world.BookingId },
    };

    private static bool Requires(CleaningSimulation world, string tool)
    {
        using var scope = world.Factory.Services.CreateScope();
        using var schema = JsonDocument.Parse(scope.ServiceProvider.GetRequiredService<IAgentToolCatalog>().Find(tool)!.Descriptor.InputSchema);
        return schema.RootElement.TryGetProperty("required", out var names) && names.EnumerateArray().Any(name => name.GetString() is "bookingId" or "propertyId");
    }

    private Task<AgentToolResult> RunAsync(
        CleaningSimulation world, string tool, object input, Func<AgentExecutionLimits, AgentExecutionLimits>? change = null, string? key = null, bool dates = false, bool askedNow = false)
    {
        var limits = new AgentExecutionLimits(40, 150_000, 60, "EUR", AgentAutonomy.WithinLimits, [tool], null);
        var body = dates ? new { from = factory.CheckOutDay.AddDays(-7), to = factory.CheckOutDay.AddDays(7) } : input;
        var call = new AgentToolCall(world.OrgId, world.OwnerId, null, $"test:{key ?? Guid.NewGuid().ToString("N")}", AgentJson.ToElement(body), DryRun: false) { AskedNow = askedNow };
        return world.InOrgAsync(services => services.GetRequiredService<IAgentToolRunner>().RunAsync(tool, call, change?.Invoke(limits) ?? limits, CancellationToken.None));
    }

    private static Task<List<ServiceRequest>> RequestsAsync(CleaningSimulation world) =>
        InDbAsync(world, db => db.ServiceRequests.AsNoTracking().Where(row => row.BookingId == world.BookingId).ToListAsync());

    private static Task<T> InDbAsync<T>(CleaningSimulation world, Func<AppDbContext, Task<T>> read) => world.InOrgAsync(services => read(services.GetRequiredService<AppDbContext>()));
}
