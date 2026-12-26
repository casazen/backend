using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>An identifier is not a permission: the tools of the stays and of the guests open only the houses of the organization, of the person and of the flow.</summary>
[Collection(StaySimulations.Name)]
public sealed class StayToolsReachPostgresTests(StaySimulationFactory factory)
{
    public static TheoryData<string> OfOneHouse() =>
    [
        StayCheckChangeTool.Name, StayOfferChangeTool.Name, StaySayNotPossibleTool.Name, GuestReadMessageTool.Name, GuestHouseInfoTool.Name, GuestReplyTool.Name,
        BookingsQuoteTool.Name, BookingsCreateTool.Name, BookingsListTool.Name, GuideStatusTool.Name, GuideSaveSectionTool.Name,
    ];

    [PostgresTheory]
    [MemberData(nameof(OfOneHouse))]
    public async Task Tool_OfAFlowForAnotherHouse_IsRefused(string tool)
    {
        var world = await WorldAsync();
        var other = await world.AddHouseAsync("Casa Altra");

        var result = await RunAsync(world, tool, InputOf(world, tool), only: other);

        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolOutOfScope, (string?)null), (result.Outcome, result.ReasonCode, result.Output?.GetRawText()));
    }

    [PostgresTheory]
    [MemberData(nameof(OfOneHouse))]
    public async Task Tool_OnTheHouseOfAnotherOrganization_IsRefused(string tool)
    {
        var theirs = await WorldAsync();
        var mine = await WorldAsync();

        var result = await RunAsync(mine, tool, InputOf(theirs, tool));

        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolOutOfScope, (string?)null), (result.Outcome, result.ReasonCode, result.Output?.GetRawText()));
    }

    [PostgresFact]
    public async Task Check_GivesWhatItsOutlineSays()
    {
        var world = await WorldAsync();

        var result = await RunAsync(world, StayCheckChangeTool.Name, InputOf(world, StayCheckChangeTool.Name));

        Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
        ToolOutline.AssertHolds(factory.Services.GetRequiredService<IAgentToolCatalog>().Find(StayCheckChangeTool.Name)!.Descriptor, result.Output!.Value);
    }

    [PostgresFact]
    public async Task List_OfAFlowForAnotherHouse_CountsOnlyThatOne()
    {
        var world = await WorldAsync();
        var other = await world.AddHouseAsync("Casa Altra");
        var there = await world.AddStayAsync(other, 20, 22);

        var all = await RunAsync(world, BookingsListTool.Name, new { });
        var some = await RunAsync(world, BookingsListTool.Name, new { }, only: other);

        Assert.Equal(2, all.Output!.Value.GetProperty("total").GetInt32());
        Assert.Equal(1, some.Output!.Value.GetProperty("total").GetInt32());
        Assert.Contains(there.ToString(), some.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(world.StayId.ToString(), some.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Quote_WithoutAHouse_OffersOnlyTheHousesOfTheFlow()
    {
        var world = await WorldAsync();
        var other = await world.AddHouseAsync("Casa Altra");

        var result = await RunAsync(world, BookingsQuoteTool.Name, new { checkIn = Iso(world, 30), nights = 2, adults = 2 }, only: other);

        Assert.Contains(other.ToString(), result.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(world.HouseId.ToString(), result.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    // The identifier of a guest opens nothing by itself, or a name and an e-mail of another organization would come out in the question to the person.
    [PostgresFact]
    public async Task Create_WithAGuestOfAnotherOrganization_DoesNotSayWhoItIs()
    {
        var theirs = await WorldAsync();
        var mine = await WorldAsync();
        var guest = await theirs.InOrgAsync(services => services.GetRequiredService<AppDbContext>().Bookings.Where(row => row.Id == theirs.StayId).Select(row => row.GuestId).SingleAsync());

        var result = await RunAsync(
            mine, BookingsCreateTool.Name,
            new { propertyId = mine.HouseId, checkIn = Iso(mine, 30), nights = 2, adults = 2, channel = "direct", priceKind = "agreed", total = 200m, guestId = guest });

        Assert.Equal((AgentStepOutcome.Rejected, NewStayCodes.GuestNotFound), (result.Outcome, result.ReasonCode));
        Assert.Null(result.Confirmation);
    }

    [PostgresFact]
    public async Task Create_TheStayThatIsAlreadyThere_GivesItBackInsteadOfASecondOne()
    {
        var world = await WorldAsync();

        var result = await RunAsync(
            world, BookingsCreateTool.Name,
            new
            {
                propertyId = world.HouseId,
                checkIn = Iso(world, StaySimulation.Arrival),
                nights = StaySimulation.Nights,
                adults = 2,
                channel = "direct",
                priceKind = "agreed",
                total = 200m,
                guestFirstName = StaySimulation.GuestFirstName,
                guestLastName = StaySimulation.GuestLastName,
                guestEmail = world.GuestEmail,
            });

        Assert.Equal((AgentStepOutcome.Rejected, NewStayCodes.AlreadyCreated), (result.Outcome, result.ReasonCode));
        Assert.Equal(world.StayId, result.Output!.Value.GetProperty("bookingId").GetGuid());
    }

    private async Task<StaySimulation> WorldAsync()
    {
        var world = new StaySimulation(factory);
        await world.BeginAsync(ProviderFault.None);
        await world.AddGuestStayAsync();
        return world;
    }

    private static object InputOf(StaySimulation world, string tool) => tool switch
    {
        StayCheckChangeTool.Name or StayOfferChangeTool.Name or StaySayNotPossibleTool.Name => new { bookingId = world.StayId, addNights = 1 },
        GuestReadMessageTool.Name or GuestHouseInfoTool.Name => new { bookingId = world.StayId },
        GuestReplyTool.Name => new { bookingId = world.StayId, text = "Buongiorno, a presto." },
        BookingsQuoteTool.Name => new { propertyId = world.HouseId, checkIn = Iso(world, 30), nights = 2, adults = 2 },
        BookingsCreateTool.Name => new
        {
            propertyId = world.HouseId,
            checkIn = Iso(world, 30),
            nights = 2,
            adults = 2,
            channel = "direct",
            priceKind = "agreed",
            total = 200m,
            guestFirstName = "Prova",
            guestEmail = world.GuestEmail,
        },
        BookingsListTool.Name or GuideStatusTool.Name => new { propertyId = world.HouseId },
        GuideSaveSectionTool.Name => new { propertyId = world.HouseId, section = "arrival", text = "Suona al campanello." },
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, null),
    };

    private static string Iso(StaySimulation world, int day) => world.Day(day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static Task<AgentToolResult> RunAsync(StaySimulation world, string tool, object input, Guid? only = null) =>
        world.InOrgAsync(services => services.GetRequiredService<IAgentToolRunner>().RunAsync(
            tool,
            new AgentToolCall(world.OrgId, world.OwnerId, null, $"test:{Guid.NewGuid():N}", AgentJson.ToElement(input), DryRun: false),
            new AgentExecutionLimits(40, 150_000, null, "EUR", AgentAutonomy.WithinLimits, [tool], only is { } house ? [house] : null),
            CancellationToken.None));
}
