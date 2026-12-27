using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Pricing.Entities;
using Casazen.Core.Pricing.Enums;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Agents.Mapping;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Casazen.Tests.Integration.Agents.Management.ManagementPolicyModel;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The revenue strategy of the organization holds what the agents prepare, whatever the words of the person or of the AI.</summary>
[Collection(ManagementCollection.Name)]
public sealed class RevenueStrategyCasesPostgresTests : PricesTestBase, IDisposable
{
    private const string Flag = $"Features:{FeatureFlags.RevenueStrategy}";
    private const string Week = "dal 2027-07-05 al 2027-07-11";

    private static readonly DateOnly First = new(2027, 7, 5);

    private readonly IConfiguration _configuration;
    private readonly string? _before;

    public RevenueStrategyCasesPostgresTests(ManagementWorld world) : base(world)
    {
        _configuration = world.Services.GetRequiredService<IConfiguration>();
        _before = _configuration[Flag];
        _configuration[Flag] = "true";
    }

    public void Dispose() => _configuration[Flag] = _before;

    [PostgresFact]
    public async Task Discount_StopsAtTheLimitAndLeavesTheFairOut_AndTheQuestionSaysIt()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await StrategyAsync(host, new OrgRevenueStrategy { MaxDropPercent = 20 }, Fair());

        var work = await AskPricesAsync(host, $"Cambia del -40% i prezzi {Week} a Casa Mare TEST", new PersonPlan().Says(PricingApplyTool.Name, PersonPlan.Yes));

        AssertDone(work);
        Assert.Equal([80m, 80m, null, null, 80m, 80m, 80m], await WrittenAsync(house, First, 7));
        var question = Assert.Single(work.Questions);
        Assert.Equal(("5", "5", "2", "Fiera TEST"), (question.Facts["nights"], question.Facts["limitedNights"], question.Facts["leftOutNights"], question.Facts["leftOutFor"]));
        using var scope = World.Services.CreateScope();
        var words = scope.ServiceProvider.GetRequiredService<AgentTexts>().Question(new AgentQuestion(question.Code, question.Facts, []), System.Globalization.CultureInfo.GetCultureInfo("it"));
        Assert.EndsWith(
            "Notti fermate a un limite della strategia dei ricavi: 5. Notti lasciate come sono per i periodi della strategia (Fiera TEST): 2.", words.Detail, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task NothingLeftToChange_SaysThatItIsTheStrategy()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await StrategyAsync(host, new OrgRevenueStrategy(), Fair());

        var result = await CallAsync(host, PricingProposeTool.Name, new { propertyIds = new[] { house }, from = First.AddDays(2), to = First.AddDays(3), how = "percent", value = -10 });

        Assert.Equal((AgentStepOutcome.Ok, PricingToolCodes.HeldByStrategy), (result.Outcome, result.ReasonCode));
        var output = result.Output!.Value;
        Assert.Equal((0, 2, "Fiera TEST"), (Number(output, "changedNights"), Number(output.GetProperty("houses")[0], "leftOutNights"), output.GetProperty("periods")[0].GetString()));
    }

    [PostgresFact]
    public async Task Off_NothingIsHeld()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await StrategyAsync(host, new OrgRevenueStrategy { MaxDropPercent = 20 }, Fair());
        _configuration[Flag] = "false";

        var result = await CallAsync(host, PricingProposeTool.Name, new { propertyIds = new[] { house }, from = First, to = First.AddDays(6), how = "percent", value = -40 });

        Assert.Equal(PricingToolCodes.Proposed, result.ReasonCode);
        Assert.Equal(7, Number(result.Output!.Value, "changedNights"));
        Assert.False(result.Output!.Value.GetProperty("houses")[0].TryGetProperty("limitedNights", out _));
    }

    [PostgresFact]
    public async Task MinimumStay_IsHeldToo()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST", minNights: 3);
        await StrategyAsync(host, new OrgRevenueStrategy { MinNightsAtLeast = 2 });

        var result = await CallAsync(host, CalendarProposeRulesTool.Name, new { propertyIds = new[] { house }, from = First, to = First, how = "minNights", value = 1 });

        var proposed = result.Output!.Value.GetProperty("houses")[0];
        Assert.Equal((2, 1), (Number(proposed.GetProperty("changes")[0], "after"), Number(proposed, "limitedNights")));
    }

    [PostgresFact]
    public async Task Strategy_IsReadWithItsAmountsByReference_AndNothingOfTheHousesOfOthers()
    {
        var (host, stranger) = (await HostAsync(), await HostAsync());
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");
        await StrategyAsync(host, new OrgRevenueStrategy { Priority = RevenuePriority.Fill, TargetOccupancyPercent = 75, LastMinuteDays = 10 }, Fair(), Of(Period("Sagra TEST", RevenueDemand.High), sea, lake), Of(Period("Lavori TEST", RevenueDemand.Low), lake));
        await InDbAsync(async db =>
        {
            db.PropertyRevenueLimits.Add(new PropertyRevenueLimit { OrgId = host.OrgId, PropertyId = sea, PriceFloor = 70m });
            await db.SaveChangesAsync();
        });
        var collaborator = await CollaboratorOfAsync(host, sea);

        var all = await CallAsync(host, RevenueStrategyTool.Name, new { });
        var ofPerson = await CallAsync(host, RevenueStrategyTool.Name, new { }, userId: collaborator);
        var nobody = await CallAsync(stranger, RevenueStrategyTool.Name, new { });

        var output = all.Output!.Value;
        ToolOutline.AssertHolds(DescriptorOf(RevenueStrategyTool.Name), output);
        Assert.Equal(("fill", 75, 10, 3), (Text(output, "priority"), Number(output, "targetOccupancyPercent"), Number(output, "lastMinuteDays"), output.GetProperty("periods").GetArrayLength()));
        Assert.Equal(Euro(70m), Text(output.GetProperty("cite"), Text(Assert.Single(output.GetProperty("houses").EnumerateArray()), "priceFloor")));
        Assert.Equal(["Fiera TEST", "Sagra TEST"], ofPerson.Output!.Value.GetProperty("periods").EnumerateArray().Select(period => Text(period, "name")).Order());
        Assert.DoesNotContain(lake.ToString("D"), ofPerson.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.False(nobody.Output!.Value.GetProperty("set").GetBoolean());
    }

    /// <summary>The ready flows hand the houses one tool gives to the next one, which refuses an archived one and all the others with it.</summary>
    [PostgresFact]
    public async Task ArchivedHouse_IsNotAmongTheHousesTheToolsGive()
    {
        var host = await HostAsync();
        var (house, archived) = (await HouseAsync(host, "Casa Mare TEST"), await HouseAsync(host, "Casa Archiviata TEST"));
        await StrategyAsync(host, new OrgRevenueStrategy(), Of(Period("Sagra TEST", RevenueDemand.High), house, archived), Of(Period("Lavori TEST", RevenueDemand.High), archived));
        await InDbAsync(db => db.Properties.IgnoreQueryFilters().Where(row => row.Id == archived).ExecuteUpdateAsync(set => set.SetProperty(row => row.ArchivedAt, DateTime.UtcNow)));

        var given = new[]
        {
            await CallAsync(host, "properties.list", new { }),
            await CallAsync(host, "calendar.availability", new { from = First, to = First.AddDays(3) }),
            await CallAsync(host, CalendarOutlookTool.Name, new { from = First, to = First.AddDays(3) }),
            await CallAsync(host, "pricing.stay_discounts", new { }),
            await CallAsync(host, RevenueStrategyTool.Name, new { }),
        };

        Assert.All(given, result =>
        {
            Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
            Assert.DoesNotContain(archived.ToString("D"), result.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
        });
        Assert.All(given[..3], result => Assert.Contains(house.ToString("D"), result.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Sagra TEST", Text(Assert.Single(given[^1].Output!.Value.GetProperty("periods").EnumerateArray()), "name"));

        var named = await CallAsync(host, "calendar.availability", new { from = First, to = First.AddDays(3), propertyIds = new[] { archived } });
        Assert.Contains(archived.ToString("D"), named.Output!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Outlook_CarriesTheStrategyAndThePeriodsOfTheNightsLookedAt()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await StrategyAsync(host, new OrgRevenueStrategy { TargetOccupancyPercent = 75 }, Fair());

        var there = (await CallAsync(host, CalendarOutlookTool.Name, new { from = First, to = First.AddDays(6), propertyIds = new[] { house } })).Output!.Value;
        var elsewhere = (await CallAsync(host, CalendarOutlookTool.Name, new { from = First.AddDays(20), to = First.AddDays(26), propertyIds = new[] { house } })).Output!.Value;

        ToolOutline.AssertHolds(DescriptorOf(CalendarOutlookTool.Name), there);
        Assert.Equal(75, Number(there.GetProperty("strategy"), "targetOccupancyPercent"));
        Assert.Equal(("Fiera TEST", "high"), (Text(there.GetProperty("periods")[0], "name"), Text(there.GetProperty("periods")[0], "demand")));
        Assert.False(elsewhere.TryGetProperty("periods", out _));
    }

    private static string Euro(decimal amount) => AgentAmounts.Format(amount, "EUR");

    private static void AssertDone(WorkDone work) => Assert.True(work.Run.Status == AgentRunStatus.Done && work.Did(PricingApplyTool.Name, PricingToolCodes.Applied), work.Story);

    private static RevenuePeriod Fair() => Period("Fiera TEST", RevenueDemand.High);

    private static RevenuePeriod Period(string name, RevenueDemand demand) => new() { Name = name, FromDate = First.AddDays(2), ToDate = First.AddDays(3), Demand = demand };

    private static RevenuePeriod Of(RevenuePeriod period, params Guid[] houses)
    {
        period.AllProperties = false;
        period.Properties = [.. houses.Select(house => new RevenuePeriodProperty { PropertyId = house })];
        return period;
    }

    private Task StrategyAsync(Host host, OrgRevenueStrategy strategy, params RevenuePeriod[] periods) => InDbAsync(async db =>
    {
        strategy.OrgId = host.OrgId;
        db.OrgRevenueStrategies.Add(strategy);
        foreach (var period in periods)
        {
            period.OrgId = host.OrgId;
            foreach (var house in period.Properties)
                house.OrgId = host.OrgId;
        }

        db.RevenuePeriods.AddRange(periods);
        await db.SaveChangesAsync();
    });
}
