using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The discounts for longer stays, from the words of the person to the house. The AI follows its instructions by rule.</summary>
[Collection(ManagementCollection.Name)]
public class StayDiscountCasesPostgresTests(ManagementWorld world) : PricesTestBase(world)
{
    private const string Read = PricingStayDiscountsTool.Name;
    private const string Write = PricingSetStayDiscountsTool.Name;
    private const string WeekAndMonth = "Metti uno sconto per soggiorni lunghi del 10% da 7 notti e del 20% da 28 notti a Casa Mare TEST";

    [PostgresFact]
    public async Task StayDiscounts_SayTheDiscountsOfEachHouse_AndThatThePortalsDoNotGetThem()
    {
        var host = await HostAsync();
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");
        await DiscountsAsync(host, sea, (28, 20m), (7, 12.5m));

        var result = await CallAsync(host, Read, new { propertyIds = new[] { sea, lake } });

        Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
        var output = result.Output!.Value;
        ToolOutline.AssertHolds(DescriptorOf(Read), output);
        Assert.Equal((2, true, false), (output.GetProperty("propertiesTotal").GetInt32(), output.GetProperty("appliesToDirectAndByHandBookings").GetBoolean(), output.GetProperty("sentToPortals").GetBoolean()));
        var houses = output.GetProperty("houses").EnumerateArray().ToDictionary(house => house.GetProperty("name").GetString()!, house => house.GetProperty("tiers").GetRawText());
        Assert.Equal("""[{"minNights":7,"percentOff":12.5},{"minNights":28,"percentOff":20}]""", houses["Casa Mare TEST"]);
        Assert.Equal("[]", houses["Casa Lago TEST"]);
    }

    [PostgresFact]
    public async Task StayDiscounts_WithoutHouses_ReadsTheOnesInReach_AndNeverTheOnesOfOthers()
    {
        var (host, stranger) = (await HostAsync(), await HostAsync());
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");
        var theirs = await HouseAsync(stranger, "Casa Altrui TEST");
        await DiscountsAsync(stranger, theirs, (7, 10m));
        var collaborator = await CollaboratorOfAsync(host, sea);

        var all = await CallAsync(host, Read);
        var ofFlow = await CallAsync(host, Read, houses: [sea]);
        var ofPerson = await CallAsync(host, Read, userId: collaborator);
        var hidden = await CallAsync(host, Read, new { propertyIds = new[] { lake } }, userId: collaborator);
        var outOfFlow = await CallAsync(host, Read, new { propertyIds = new[] { lake } }, houses: [sea]);
        var ofOthers = await CallAsync(host, Read, new { propertyIds = new[] { theirs } });
        var ofAnotherOrganization = await CallAsync(host, Read, new { propertyIds = new[] { sea } }, userId: stranger.UserId);

        Assert.Equal(["Casa Lago TEST", "Casa Mare TEST"], Names(all));
        Assert.Equal(["Casa Mare TEST"], Names(ofFlow));
        Assert.Equal(["Casa Mare TEST"], Names(ofPerson));
        Assert.Equal(
            [AgentReasons.ToolForbidden, AgentReasons.ToolOutOfScope, AgentReasons.ToolOutOfScope, AgentReasons.ToolForbidden],
            new[] { hidden, outOfFlow, ofOthers, ofAnotherOrganization }.Select(refused => refused.Outcome == AgentStepOutcome.Rejected ? refused.ReasonCode : "done"));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_AsksWithTheBeforeAndTheAfterInWords_AndWritesNothing()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var asked = await CallAsync(host, Write, Discounts([house], (7, 10m), (28, 20m)), dryRun: true);

        Assert.Equal((AgentStepOutcome.NeedsConfirmation, Write), (asked.Outcome, asked.ReasonCode));
        var facts = asked.Confirmation!.Facts!;
        Assert.Equal(("Casa Mare TEST", "nessuno sconto", "7 notti −10%, 28 notti −20%", 3), (facts["houses"], facts["before"], facts["after"], facts.Count));
        Assert.True(asked.Confirmation.Input is null && asked.Confirmation.Amount is null);
        Assert.False(asked.Output!.Value.GetProperty("sentToPortals").GetBoolean());
        Assert.Empty(await StoredAsync(house));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_FromTheWordsToTheHouse_AfterTheYes()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var other = await HouseAsync(host, "Casa Lago TEST");

        var work = await AskRevenueAsync(host, WeekAndMonth, Yes());

        AssertSaved(work);
        Assert.Equal([(7, 10m), (28, 20m)], await StoredAsync(house));
        Assert.Empty(await StoredAsync(other));
        var question = Assert.Single(work.Questions);
        Assert.Equal((Write, "Casa Mare TEST", "nessuno sconto", "7 notti −10%, 28 notti −20%"), (question.Code, question.Facts["houses"], question.Facts["before"], question.Facts["after"]));
        Assert.Contains("ai portali non arrivano", work.Summary, StringComparison.Ordinal);
        Assert.Contains($"/app/short-rent/properties/create?propertyId={house:D}&step=prices", work.Pages);
    }

    [PostgresFact]
    public async Task SetStayDiscounts_OfMoreHouses_IsOneYes_AndSaysHouseByHouseWhatThereIsNow()
    {
        var host = await HostAsync();
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");
        var hill = await HouseAsync(host, "Casa Colle TEST");
        await DiscountsAsync(host, sea, (7, 5m));
        await DiscountsAsync(host, hill, (7, 10m), (28, 20m));

        var work = await AskRevenueAsync(host, "Metti uno sconto per soggiorni lunghi del 10% da 7 notti e del 20% da 28 notti a Casa Mare TEST, Casa Lago TEST e Casa Colle TEST", Yes());

        AssertSaved(work);
        var question = Assert.Single(work.Questions);
        Assert.Equal(
            ("Casa Lago TEST, Casa Mare TEST", "Casa Lago TEST: nessuno sconto; Casa Mare TEST: 7 notti −5%", "7 notti −10%, 28 notti −20%"),
            (question.Facts["houses"], question.Facts["before"], question.Facts["after"]));
        foreach (var house in new[] { sea, lake, hill })
            Assert.Equal([(7, 10m), (28, 20m)], await StoredAsync(house));
        Assert.Equal(2, work.Pages.Count(page => page.EndsWith("&step=prices", StringComparison.Ordinal)));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_WithNoDiscount_TakesThemAllAway()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await DiscountsAsync(host, house, (7, 10m), (28, 20m));

        var work = await AskRevenueAsync(host, "Togli gli sconti per soggiorni lunghi a Casa Mare TEST", Yes());

        AssertSaved(work);
        Assert.Equal(("7 notti −10%, 28 notti −20%", "nessuno sconto"), (work.Questions[0].Facts["before"], work.Questions[0].Facts["after"]));
        Assert.Empty(await StoredAsync(house));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_AlreadyLikeThis_IsRefusedAndNobodyIsAsked()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await DiscountsAsync(host, house, (7, 10m), (28, 20m));

        var refused = await CallAsync(host, Write, Discounts([house], (28, 20m), (7, 10m)), dryRun: true);
        var work = await AskRevenueAsync(host, WeekAndMonth, person: null);

        Assert.Equal((AgentStepOutcome.Rejected, StayDiscountToolCodes.NothingToChange), (refused.Outcome, refused.ReasonCode));
        Assert.True(work.Run.Status == AgentRunStatus.Done && work.Refused(Write, StayDiscountToolCodes.NothingToChange), work.Story);
        Assert.Empty(work.Questions);
        Assert.Equal("Gli sconti sono già così.", work.Summary);
    }

    [PostgresFact]
    public async Task SetStayDiscounts_CutOffAfterItSaved_IsSaidToBeDone()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await DiscountsAsync(host, house, (7, 10m));
        var input = Discounts([house], (7, 10m));
        var key = $"test:{Guid.NewGuid():N}";
        await InDbAsync(async db =>
        {
            db.AgentToolExecutions.Add(new AgentToolExecution
            {
                OrgId = host.OrgId,
                Key = key,
                UserId = host.UserId,
                Tool = Write,
                ToolVersion = 1,
                StartedAt = Now,
                InputHash = AgentToolInput.Fingerprint(DescriptorOf(Write), AgentJson.ToElement(input)),
            });
            await db.SaveChangesAsync();
        });

        var again = await CallAsync(host, Write, input, key: key);

        Assert.Equal((AgentStepOutcome.Ok, StayDiscountToolCodes.Saved), (again.Outcome, again.ReasonCode));
        Assert.Equal([(7, 10m)], await StoredAsync(house));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_PersonSaysNo_NothingIsWritten()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskRevenueAsync(host, WeekAndMonth, new PersonPlan().Says(Write, PersonPlan.No, PersonPlan.Yes));

        Assert.Single(work.Questions);
        Assert.Equal("Non ho cambiato nessuno sconto.", work.Summary);
        Assert.Empty(await StoredAsync(house));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_DiscountsMoveWhileThePersonThinks_TheOldYesIsNotEnough()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var moved = false;

        var work = await AskRevenueAsync(host, WeekAndMonth, new PersonPlan().Says(Write, PersonPlan.Yes, PersonPlan.Yes), beforeAnswer: async _ =>
        {
            if (!moved)
                await DiscountsAsync(host, house, (14, 15m));
            moved = true;
        });

        AssertSaved(work);
        Assert.Equal(["nessuno sconto", "14 notti −15%"], work.Questions.Select(question => question.Facts["before"]));
        Assert.Equal([(7, 10m), (28, 20m)], await StoredAsync(house));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_WhatCannotBeSaved_IsRefusedWithItsReason()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var lease = await HouseAsync(host, "Casa Affitto TEST");
        await InDbAsync(async db =>
        {
            (await db.Properties.SingleAsync(property => property.Id == lease)).RentalMode = RentalMode.Long;
            await db.SaveChangesAsync();
        });
        (string Why, Dictionary<string, object> Input, string Reason)[] cases =
        [
            ("two discounts from the same nights", Discounts([house], (7, 10m), (7, 20m)), StayDiscountErrorCodes.DiscountsInvalid),
            ("more discounts than a house can have", Discounts([house], (2, 1m), (3, 2m), (4, 3m), (5, 4m), (6, 5m), (7, 6m)), AgentReasons.ToolInputInvalid),
            ("a discount from one night", Discounts([house], (1, 10m)), AgentReasons.ToolInputInvalid),
            ("more than the whole price", Discounts([house], (7, 101m)), AgentReasons.ToolInputInvalid),
            ("less than one per cent", Discounts([house], (7, 0.5m)), AgentReasons.ToolInputInvalid),
            ("no house", Discounts([], (7, 10m)), AgentReasons.ToolInputInvalid),
            ("a house for long leases", Discounts([house, lease], (7, 10m)), ManualBlockErrorCodes.PropertyNotFound),
        ];

        foreach (var (why, input, reason) in cases)
        {
            var result = await CallAsync(host, Write, input, dryRun: true);
            Assert.True((result.Outcome, result.ReasonCode) == (AgentStepOutcome.Rejected, reason), $"{why}: {result.Outcome} {result.ReasonCode}");
        }

        var noLease = await CallAsync(host, Read, new { propertyIds = new[] { lease } });
        Assert.Equal((AgentStepOutcome.Rejected, ManualBlockErrorCodes.PropertyNotFound), (noLease.Outcome, noLease.ReasonCode));
        Assert.Empty(await StoredAsync(house));
    }

    [PostgresFact]
    public async Task SetStayDiscounts_WhoCannotWriteOrDoesNotReachTheHouse_IsStopped()
    {
        var (host, stranger) = (await HostAsync(), await HostAsync());
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");
        var theirs = await HouseAsync(stranger, "Casa Altrui TEST");
        var collaborator = await MemberAsync(host, OrgRole.Collaborator);
        var ofTheSea = await CollaboratorOfAsync(host, sea);
        var manager = await MemberAsync(host, OrgRole.PropertyManager);
        var onLake = Discounts([lake], (7, 10m));

        var readOnly = await CallAsync(host, Write, onLake, dryRun: true, userId: collaborator);
        var canRead = await CallAsync(host, Read, new { propertyIds = new[] { lake } }, userId: collaborator);
        var outOfReach = await CallAsync(host, Write, onLake, dryRun: true, userId: ofTheSea);
        var notEvenRead = await CallAsync(host, Read, new { propertyIds = new[] { sea, lake } }, userId: ofTheSea);
        var outOfFlow = await CallAsync(host, Write, onLake, dryRun: true, houses: [sea]);
        var ofOthers = await CallAsync(host, Write, Discounts([theirs], (7, 10m)), dryRun: true);
        var ofAnotherOrganization = await CallAsync(host, Write, onLake, dryRun: true, userId: stranger.UserId);
        var whoCanWrite = await CallAsync(host, Write, onLake, dryRun: true, userId: manager);
        var withoutAYes = await CallAsync(host, Write, onLake);

        Assert.Equal(
            [AgentReasons.ToolForbidden, AgentReasons.ToolForbidden, AgentReasons.ToolForbidden, AgentReasons.ToolOutOfScope, AgentReasons.ToolOutOfScope, AgentReasons.ToolForbidden],
            new[] { readOnly, outOfReach, notEvenRead, outOfFlow, ofOthers, ofAnotherOrganization }.Select(refused => refused.Outcome == AgentStepOutcome.Rejected ? refused.ReasonCode : "done"));
        Assert.Equal((AgentStepOutcome.Ok, AgentStepOutcome.NeedsConfirmation, AgentStepOutcome.NeedsConfirmation), (canRead.Outcome, whoCanWrite.Outcome, withoutAYes.Outcome));
        Assert.Empty(await StoredAsync(sea));
        Assert.Empty(await StoredAsync(lake));
        Assert.Empty(await StoredAsync(theirs));
    }

    [PostgresFact]
    public async Task WithoutTheModuleOfThePrices_TheDiscountsAreNotThere_AndTheCalendarStillIs()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await WithoutModuleAsync(host, "revenue");
        var day = DateOnly.FromDateTime(ManagementWorld.Morning.UtcDateTime);

        var read = await CallAsync(host, Read, new { propertyIds = new[] { house } });
        var written = await CallAsync(host, Write, Discounts([house], (7, 10m)), dryRun: true);
        var outlook = await CallAsync(host, CalendarOutlookTool.Name, new { from = day, to = day.AddDays(6), propertyIds = new[] { house } });
        var rules = await CallAsync(host, CalendarProposeRulesTool.Name, new { propertyIds = new[] { house }, from = day, to = day.AddDays(6), how = "closeArrivals" });

        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolModuleMissing), (read.Outcome, read.ReasonCode));
        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolModuleMissing), (written.Outcome, written.ReasonCode));
        Assert.Equal((AgentStepOutcome.Ok, AgentStepOutcome.Ok), (outlook.Outcome, rules.Outcome));
    }

    private static PersonPlan Yes() => new PersonPlan().Says(Write, PersonPlan.Yes);

    private static Dictionary<string, object> Discounts(Guid[] houses, params (int Nights, decimal Percent)[] tiers) =>
        new() { ["propertyIds"] = houses, ["tiers"] = tiers.Select(tier => new { minNights = tier.Nights, percentOff = tier.Percent }).ToList() };

    private static List<string> Names(AgentToolResult discounts) => [.. discounts.Output!.Value.GetProperty("houses").EnumerateArray().Select(house => house.GetProperty("name").GetString()!)];

    private static void AssertSaved(WorkDone work) =>
        Assert.True(work.Run.Status == AgentRunStatus.Done && work.Did(Write, StayDiscountToolCodes.Saved), work.Story);

    private Task<List<(int Nights, decimal Percent)>> StoredAsync(Guid house) => FromDbAsync(async db =>
        (await db.PropertyStayDiscounts.IgnoreQueryFilters().AsNoTracking().Where(discount => discount.PropertyId == house).OrderBy(discount => discount.MinNights).ToListAsync())
        .Select(discount => (discount.MinNights, discount.PercentOff)).ToList());
}
