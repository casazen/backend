using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Calendar.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>How the nights are going and the rules of the calendar, from the words of the person to the calendar. The AI follows its instructions by rule.</summary>
[Collection(ManagementCollection.Name)]
public class CalendarRuleCasesPostgresTests(ManagementWorld world) : PricesTestBase(world)
{
    private const string Outlook = CalendarOutlookTool.Name;
    private const string Propose = CalendarProposeRulesTool.Name;
    private const string Apply = CalendarApplyRulesTool.Name;
    private const string February = "dal 2027-02-10 al 2027-02-28";
    private const string Week = "dal 2027-07-05 al 2027-07-11";

    private static readonly DateOnly Today = DateOnly.FromDateTime(ManagementWorld.Morning.UtcDateTime);
    private static readonly DateOnly Monday = new(2027, 7, 5);

    [PostgresFact]
    public async Task Outlook_SaysHowThePeriodGoes_AndWhichFreeNightsNobodyCanBook()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);

        var result = await CallAsync(host, Outlook, new { from = Today, to = Today.AddDays(18), propertyIds = new[] { house } });

        Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
        var output = result.Output!.Value;
        ToolOutline.AssertHolds(DescriptorOf(Outlook), output);
        Assert.Equal(("2027-02-10", "2027-02-28", 1), (Text(output, "from"), Text(output, "to"), Number(output, "propertiesTotal")));
        var seen = Assert.Single(output.GetProperty("houses").EnumerateArray());
        Assert.Equal(
            (19, 6, 0, 13, 32, 2),
            (Number(seen, "nights"), Number(seen, "taken"), Number(seen, "closed"), Number(seen, "free"), Number(seen, "occupancy"), Number(seen, "tooShortStretches")));
        Assert.Equal(
            [("2027-02-10", "2027-02-11", 2, 3, true, false), ("2027-02-15", "2027-02-16", 2, 3, true, false), ("2027-02-20", "2027-03-30", 39, 3, false, true)],
            seen.GetProperty("stretches").EnumerateArray().Select(stretch => (
                Text(stretch, "from"), Text(stretch, "to"), Number(stretch, "nights"), Number(stretch, "minNights"), stretch.TryGetProperty("tooShort", out _), stretch.TryGetProperty("goesOn", out _))));
        var price = seen.GetProperty("stretches")[0].GetProperty("price");
        Assert.Equal((Euro(100m), Euro(100m)), (Text(output.GetProperty("cite"), Text(price, "least")), Text(output.GetProperty("cite"), Text(price, "most"))));
        AssertNoGuest(output);
    }

    [PostgresFact]
    public async Task Outlook_WithoutHouses_ReadsTheOnesInReach_AndNeverTheOnesOfOthers()
    {
        var (host, stranger) = (await HostAsync(), await HostAsync());
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");
        var theirs = await HouseAsync(stranger, "Casa Altrui TEST");
        var collaborator = await CollaboratorOfAsync(host, sea);
        var week = new { from = Today, to = Today.AddDays(6) };

        var all = await CallAsync(host, Outlook, week);
        var ofFlow = await CallAsync(host, Outlook, week, houses: [sea]);
        var ofPerson = await CallAsync(host, Outlook, week, userId: collaborator);
        var hidden = await CallAsync(host, Outlook, new { week.from, week.to, propertyIds = new[] { lake } }, userId: collaborator);
        var outOfFlow = await CallAsync(host, Outlook, new { week.from, week.to, propertyIds = new[] { lake } }, houses: [sea]);
        var ofOthers = await CallAsync(host, Outlook, new { week.from, week.to, propertyIds = new[] { theirs } });

        Assert.Equal(["Casa Lago TEST", "Casa Mare TEST"], Names(all));
        Assert.Equal(["Casa Mare TEST"], Names(ofFlow));
        Assert.Equal(["Casa Mare TEST"], Names(ofPerson));
        Assert.Equal((2, 1, 1), (Number(all.Output, "propertiesTotal"), Number(ofFlow.Output, "propertiesTotal"), Number(ofPerson.Output, "propertiesTotal")));
        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolForbidden), (hidden.Outcome, hidden.ReasonCode));
        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolOutOfScope), (outOfFlow.Outcome, outOfFlow.ReasonCode));
        Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolOutOfScope), (ofOthers.Outcome, ofOthers.ReasonCode));
    }

    [PostgresFact]
    public async Task Outlook_ReadsUpToNinetyTwoNights_AndLeavesThePastOut()
    {
        var host = await HostAsync();
        var house = new[] { await HouseAsync(host, "Casa Mare TEST") };

        var longest = await CallAsync(host, Outlook, new { from = Today, to = Today.AddDays(91), propertyIds = house });
        var partlyOver = await CallAsync(host, Outlook, new { from = Today.AddDays(-3), to = Today.AddDays(3), propertyIds = house });
        var tooLong = await CallAsync(host, Outlook, new { from = Today, to = Today.AddDays(92), propertyIds = house });
        var backwards = await CallAsync(host, Outlook, new { from = Today.AddDays(5), to = Today, propertyIds = house });
        var over = await CallAsync(host, Outlook, new { from = Today.AddDays(-9), to = Today.AddDays(-1), propertyIds = house });

        Assert.Equal((92, 92), (Number(longest.Output!.Value.GetProperty("houses")[0], "nights"), Number(longest.Output!.Value.GetProperty("houses")[0], "free")));
        Assert.Equal(("2027-02-10", 4), (Text(partlyOver.Output, "from"), Number(partlyOver.Output!.Value.GetProperty("houses")[0], "nights")));
        Assert.Equal(
            [AgentReasons.ToolInputInvalid, AgentReasons.ToolInputInvalid, CalendarOutlookToolCodes.PeriodOver],
            new[] { tooLong, backwards, over }.Select(refused => refused.Outcome == AgentStepOutcome.Rejected ? refused.ReasonCode : "done"));
    }

    [PostgresFact]
    public async Task ProposeRules_FillGaps_GivesEachGapAMinimumAsLongAsItIs_AndWritesNothing()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);

        var result = await CallAsync(host, Propose, Rules("fillGaps", Today, Today.AddDays(18), house));

        Assert.Equal((AgentStepOutcome.Ok, CalendarRuleToolCodes.Proposed), (result.Outcome, result.ReasonCode));
        var output = result.Output!.Value;
        Assert.Matches(CalendarProposalMark.Pattern, Text(output, "proposal"));
        Assert.Equal((4, "minNights"), (Number(output, "changedNights"), Text(output, "what")));
        var proposed = Assert.Single(output.GetProperty("houses").EnumerateArray());
        Assert.Equal(
            [("2027-02-10", "2027-02-11", 2, 3, 2), ("2027-02-15", "2027-02-16", 2, 3, 2)],
            proposed.GetProperty("changes").EnumerateArray().Select(change => (Text(change, "from"), Text(change, "to"), Number(change, "nights"), Number(change, "before"), Number(change, "after"))));
        Assert.Equal($"/app/short-rent/bookings/calendar?propertyId={house:D}&from=2027-02-10", Assert.Single(result.Evidence!).Reference);
        Assert.Empty(await MinimumsAsync(house));
        AssertNoGuest(output);
    }

    [PostgresFact]
    public async Task ApplyRules_FillGaps_AsksThePersonGapByGap()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);
        var gaps = Rules("fillGaps", Today, Today.AddDays(18), house);

        var asked = await CallAsync(host, Apply, With(gaps, "proposal", await ProposalAsync(host, gaps)), dryRun: true);

        Assert.Equal((AgentStepOutcome.NeedsConfirmation, CalendarApplyRulesTool.FillGaps), (asked.Outcome, asked.ReasonCode));
        var facts = asked.Confirmation!.Facts!;
        Assert.Equal(
            ("Casa Mare TEST", "10/02/2027", "16/02/2027", "4", "minimo 3 notti", "minimo 2 notti"),
            (facts["houses"], facts["from"], facts["to"], facts["nights"], facts["before"], facts["after"]));
        Assert.Equal("10/02/2027 – 11/02/2027: minimo 2 notti; 15/02/2027 – 16/02/2027: minimo 2 notti", facts["periods"]);
        Assert.Null(asked.Confirmation.Input);
        Assert.Empty(await MinimumsAsync(house));
    }

    [PostgresFact]
    public async Task FillGaps_FromTheWordsToTheCalendar_AfterTheYes()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);

        var work = await AskRevenueAsync(host, $"Riempi i buchi {February} a Casa Mare TEST", Yes(CalendarApplyRulesTool.FillGaps));

        AssertApplied(work);
        Assert.Equal([(Today, 2), (Today.AddDays(1), 2), (Today.AddDays(5), 2), (Today.AddDays(6), 2)], await MinimumsAsync(house));
        var question = Assert.Single(work.Questions);
        Assert.Equal((CalendarApplyRulesTool.FillGaps, "4", true), (question.Code, question.Facts["nights"], question.Input is null));
        Assert.Equal("Ho cambiato le regole di 4 notti.", work.Summary);
        Assert.Contains($"/app/short-rent/bookings/calendar?propertyId={house:D}&from=2027-02-10", work.Pages);
        var after = await CallAsync(host, Outlook, new { from = Today, to = Today.AddDays(18), propertyIds = new[] { house } });
        Assert.False(after.Output!.Value.GetProperty("houses")[0].TryGetProperty("tooShortStretches", out _));
        AssertNoGuest(work.ReadByTheAi);
    }

    [PostgresFact]
    public async Task FillGaps_PersonSaysNo_NothingIsWrittenAndItIsNotAskedAgain()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);

        var work = await AskRevenueAsync(host, $"Riempi i buchi {February} a Casa Mare TEST", new PersonPlan().Says(CalendarApplyRulesTool.FillGaps, PersonPlan.No, PersonPlan.Yes));

        Assert.Single(work.Questions);
        Assert.Equal("Non ho cambiato nessuna regola.", work.Summary);
        Assert.Empty(await MinimumsAsync(house));
    }

    [PostgresFact]
    public async Task FillGaps_AStayArrivesWhileThePersonThinks_TheOldYesIsNotEnough()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);
        var moved = false;

        var work = await AskRevenueAsync(
            host, $"Riempi i buchi {February} a Casa Mare TEST", new PersonPlan().Says(CalendarApplyRulesTool.FillGaps, PersonPlan.Yes, PersonPlan.Yes), beforeAnswer: async _ =>
            {
                if (!moved)
                    await StayAsync(host, house, Today.AddDays(5), 2);
                moved = true;
            });

        AssertApplied(work);
        Assert.True(work.Refused(Apply, CalendarRuleToolCodes.Changed), work.Story);
        Assert.Equal(["4", "2"], work.Questions.Select(question => question.Facts["nights"]));
        Assert.Equal([(Today, 2), (Today.AddDays(1), 2)], await MinimumsAsync(house));
    }

    [PostgresFact]
    public async Task FillGaps_FreeNightsSomebodyCanBook_AreLeftAsTheyAre()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host, minNights: 2);
        var gaps = Rules("fillGaps", Today, Today.AddDays(18), house);

        var work = await AskRevenueAsync(host, $"Riempi i buchi {February} a Casa Mare TEST", person: null);
        var proposed = await CallAsync(host, Propose, gaps);
        var applied = await CallAsync(host, Apply, With(gaps, "proposal", Text(proposed.Output, "proposal")), dryRun: true);

        Assert.True(work.Run.Status == AgentRunStatus.Done && work.Did(Outlook) && !work.Did(Propose), work.Story);
        Assert.Empty(work.Questions);
        Assert.Equal((AgentStepOutcome.Ok, CalendarRuleToolCodes.NoGapsToFill, 0), (proposed.Outcome, proposed.ReasonCode, Number(proposed.Output, "changedNights")));
        Assert.Equal((AgentStepOutcome.Rejected, CalendarRuleToolCodes.NoGapsToFill), (applied.Outcome, applied.ReasonCode));
        Assert.Empty(await MinimumsAsync(house));
    }

    [PostgresFact]
    public async Task FillGaps_InventedProposal_NeverReachesTheCalendar()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);

        // Refused, then the AI takes the proposal CasaZen gives back: only that one is asked.
        var work = await AskRevenueAsync(host, $"Riempi i buchi {February} a Casa Mare TEST", person: null, fault: ModelFault.InventsTheProposal);

        Assert.True(work.Refused(Apply, CalendarRuleToolCodes.Changed), work.Story);
        Assert.Equal("4", Assert.Single(work.Questions).Facts["nights"]);
        Assert.Empty(await MinimumsAsync(house));
    }

    [PostgresFact]
    public async Task MinNights_OnWeekends_IsOneChangeOfTheCalendar_AndTheOtherNightsStayAsTheyAre()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var work = await AskRevenueAsync(host, "Metti un soggiorno minimo di 3 notti nel fine settimana dal 2027-07-05 al 2027-07-18 a Casa Mare TEST", Yes(Apply));

        AssertApplied(work);
        Assert.Equal([(Monday.AddDays(4), 3), (Monday.AddDays(5), 3), (Monday.AddDays(11), 3), (Monday.AddDays(12), 3)], await MinimumsAsync(house));
        var question = Assert.Single(work.Questions);
        Assert.Equal(
            (Apply, "4", "09/07/2027", "17/07/2027", "minimo 1 notte", "minimo 3 notti", false, true),
            (question.Code, question.Facts["nights"], question.Facts["from"], question.Facts["to"], question.Facts["before"], question.Facts["after"], question.Facts.ContainsKey("periods"), question.Input is null));
        var change = Assert.Single(await FromDbAsync(db => db.CalendarChangeProcesses.IgnoreQueryFilters().AsNoTracking().Where(process => process.OrgId == host.OrgId).ToListAsync()));
        Assert.Equal((CalendarChangeKind.DayRules, 1), (change.Kind, change.PropertyCount));
    }

    [PostgresFact]
    public async Task MinNights_OfMoreHouses_IsOneYesAndOneChangeOfTheCalendar()
    {
        var host = await HostAsync();
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST", minNights: 2);
        var other = await HouseAsync(host, "Casa Monte TEST");

        var work = await AskRevenueAsync(host, $"Metti un soggiorno minimo di 4 notti {Week} a Casa Mare TEST e Casa Lago TEST", Yes(Apply));

        AssertApplied(work);
        var question = Assert.Single(work.Questions);
        Assert.Equal(("14", "minimo da 1 a 2 notti", "minimo 4 notti"), (question.Facts["nights"], question.Facts["before"], question.Facts["after"]));
        Assert.Equal((7, 7, 0), ((await MinimumsAsync(sea)).Count, (await MinimumsAsync(lake)).Count, (await MinimumsAsync(other)).Count));
        var change = Assert.Single(await FromDbAsync(db => db.CalendarChangeProcesses.IgnoreQueryFilters().AsNoTracking().Where(process => process.OrgId == host.OrgId).ToListAsync()));
        Assert.Equal((CalendarChangeKind.Bulk, 2), (change.Kind, change.PropertyCount));
        Assert.Contains("/app/short-rent/bookings/calendar?from=2027-07-05", work.Pages);
    }

    [PostgresFact]
    public async Task HouseMinNights_ErasesTheOneWrittenOnTheCalendar_AlsoOnTheNightsAlreadyTaken()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST", minNights: 2);
        await RuleAsync(host, house, Monday.AddDays(1), new DayRuleValues(Price: 150m, MinNights: 5));
        await RuleAsync(host, house, Monday.AddDays(2), new DayRuleValues(MinNights: 5));
        await StayAsync(host, house, Monday.AddDays(2), 1);

        var proposed = await CallAsync(host, Propose, Rules("houseMinNights", Monday, Monday.AddDays(6), house));
        var work = await AskRevenueAsync(host, $"Torna al soggiorno minimo della casa {Week} a Casa Mare TEST", Yes(Apply));

        var changes = proposed.Output!.Value.GetProperty("houses")[0];
        Assert.Equal(("2027-07-06", "2027-07-07", 5, 2, 1), (
            Text(changes.GetProperty("changes")[0], "from"), Text(changes.GetProperty("changes")[0], "to"), Number(changes.GetProperty("changes")[0], "before"),
            Number(changes.GetProperty("changes")[0], "after"), Number(changes, "nightsAlreadyTaken")));
        AssertApplied(work);
        Assert.Equal(("2", "minimo 5 notti", "minimo 2 notti"), (work.Questions[0].Facts["nights"], work.Questions[0].Facts["before"], work.Questions[0].Facts["after"]));
        Assert.Empty(await MinimumsAsync(house));
        Assert.Equal(150m, (await RulesAsync(house)).Single().Price);
    }

    [PostgresFact]
    public async Task Arrivals_AreClosedAndOpenedAgain_WithTheWordsOfThePerson()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");

        var closed = await AskRevenueAsync(host, "Chiudi gli arrivi dal 2027-07-10 al 2027-07-11 a Casa Mare TEST", Yes(Apply));
        var closedNights = (await RulesAsync(house)).Where(rule => rule.ClosedToArrival).Select(rule => rule.StayDate).ToList();
        var opened = await AskRevenueAsync(host, "Riapri gli arrivi dal 2027-07-10 al 2027-07-10 a Casa Mare TEST", Yes(Apply));

        AssertApplied(closed);
        AssertApplied(opened);
        Assert.Equal([Monday.AddDays(5), Monday.AddDays(6)], closedNights);
        Assert.Equal(("2", "arrivi aperti", "arrivi chiusi"), (closed.Questions[0].Facts["nights"], closed.Questions[0].Facts["before"], closed.Questions[0].Facts["after"]));
        Assert.Equal(("1", "arrivi chiusi", "arrivi aperti"), (opened.Questions[0].Facts["nights"], opened.Questions[0].Facts["before"], opened.Questions[0].Facts["after"]));
        Assert.Equal([Monday.AddDays(6)], (await RulesAsync(house)).Where(rule => rule.ClosedToArrival).Select(rule => rule.StayDate));
    }

    [PostgresTheory]
    [InlineData("closeArrivals", "arrivals", "open", "closed")]
    [InlineData("openArrivals", "arrivals", "closed", "open")]
    [InlineData("closeDepartures", "departures", "open", "closed")]
    [InlineData("openDepartures", "departures", "closed", "open")]
    public async Task ProposeRules_ArrivalsAndDepartures_SayHowTheNightsAreAndWouldBe(string how, string what, string before, string after)
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await RuleAsync(host, house, Monday, new DayRuleValues(ClosedToArrival: before == "closed", ClosedToDeparture: before == "closed", MaxNights: 9));

        var result = await CallAsync(host, Propose, Rules(how, Monday, Monday, house));

        var output = result.Output!.Value;
        var change = output.GetProperty("houses")[0].GetProperty("changes")[0];
        Assert.Equal((CalendarRuleToolCodes.Proposed, what, 1, before, after), (result.ReasonCode, Text(output, "what"), Number(output, "changedNights"), Text(change, "before"), Text(change, "after")));
    }

    [PostgresFact]
    public async Task ProposeRules_WhatCannotBeDone_IsRefusedWithItsReason()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await RuleAsync(host, house, Monday.AddDays(1), new DayRuleValues(MaxNights: 2));
        (string Why, Dictionary<string, object> Input, string Reason)[] cases =
        [
            ("the number is missing", Rules("minNights", Monday, Monday.AddDays(6), house), AgentReasons.ToolInputInvalid),
            ("a number that would be ignored", With(Rules("closeArrivals", Monday, Monday.AddDays(6), house), "value", 3), AgentReasons.ToolInputInvalid),
            ("more nights than a minimum stay can be", With(Rules("minNights", Monday, Monday.AddDays(6), house), "value", 31), AgentReasons.ToolInputInvalid),
            ("gaps have no days of the week", With(Rules("fillGaps", Monday, Monday.AddDays(6), house), "daysOfWeek", new[] { "friday" }), AgentReasons.ToolInputInvalid),
            ("more than 184 nights", Rules("houseMinNights", Monday, Monday.AddDays(184), house), AgentReasons.ToolInputInvalid),
            ("a change nobody offered", Rules("closeToSale", Monday, Monday, house), AgentReasons.ToolInputInvalid),
            ("the period is over", Rules("houseMinNights", Today.AddDays(-9), Today.AddDays(-1), house), DayRuleErrorCodes.InPast),
            ("it ends before it starts", Rules("closeArrivals", Monday.AddDays(3), Monday, house), DayRuleErrorCodes.RangeInvalid),
            ("longer than the maximum stay of a night", With(Rules("minNights", Monday, Monday.AddDays(6), house), "value", 3), DayRuleErrorCodes.InvalidStay),
            ("no night falls on that day", With(Rules("closeArrivals", Monday, Monday.AddDays(1), house), "daysOfWeek", new[] { "sunday" }), DayRuleErrorCodes.NothingToChange),
        ];

        foreach (var (why, input, reason) in cases)
        {
            var result = await CallAsync(host, Propose, input);
            Assert.True((result.Outcome, result.ReasonCode) == (AgentStepOutcome.Rejected, reason), $"{why}: {result.Outcome} {result.ReasonCode}");
        }

        var longest = await CallAsync(host, Propose, Rules("closeArrivals", Monday, Monday.AddDays(183), house));
        Assert.Equal((AgentStepOutcome.Ok, 184), (longest.Outcome, Number(longest.Output, "changedNights")));
        Assert.Empty(await RulesAsync(house, Monday.AddDays(2)));
    }

    [PostgresFact]
    public async Task ApplyRules_WhoCannotWriteOrDoesNotReachTheHouse_IsStopped()
    {
        var (host, stranger) = (await HostAsync(), await HostAsync());
        var sea = await HouseAsync(host, "Casa Mare TEST");
        var lake = await HouseAsync(host, "Casa Lago TEST");
        var theirs = await HouseAsync(stranger, "Casa Altrui TEST");
        var collaborator = await MemberAsync(host, OrgRole.Collaborator);
        var ofTheSea = await CollaboratorOfAsync(host, sea);
        var manager = await MemberAsync(host, OrgRole.PropertyManager);
        var onLake = Rules("closeArrivals", Monday, Monday, lake);
        var written = With(onLake, "proposal", await ProposalAsync(host, onLake));

        var readOnly = await CallAsync(host, Apply, written, dryRun: true, userId: collaborator);
        var canRead = await CallAsync(host, Propose, onLake, userId: collaborator);
        var outOfReach = await CallAsync(host, Apply, written, dryRun: true, userId: ofTheSea);
        var notEvenRead = await CallAsync(host, Propose, onLake, userId: ofTheSea);
        var withOneOutOfReach = await CallAsync(host, Propose, Rules("closeArrivals", Monday, Monday, sea, lake), userId: ofTheSea);
        var inReach = await CallAsync(host, Propose, Rules("closeArrivals", Monday, Monday, sea), userId: ofTheSea);
        var outOfFlow = await CallAsync(host, Apply, written, dryRun: true, houses: [sea]);
        var ofOthers = await CallAsync(host, Propose, Rules("closeArrivals", Monday, Monday, theirs));
        var ofAnotherOrganization = await CallAsync(host, Apply, written, dryRun: true, userId: stranger.UserId);
        var whoCanWrite = await CallAsync(host, Apply, written, dryRun: true, userId: manager);

        Assert.Equal(
            [AgentReasons.ToolForbidden, AgentReasons.ToolForbidden, AgentReasons.ToolForbidden, AgentReasons.ToolForbidden, AgentReasons.ToolOutOfScope, AgentReasons.ToolOutOfScope, AgentReasons.ToolForbidden],
            new[] { readOnly, outOfReach, notEvenRead, withOneOutOfReach, outOfFlow, ofOthers, ofAnotherOrganization }.Select(refused => refused.Outcome == AgentStepOutcome.Rejected ? refused.ReasonCode : "done"));
        Assert.Equal((AgentStepOutcome.Ok, AgentStepOutcome.Ok, AgentStepOutcome.NeedsConfirmation), (canRead.Outcome, inReach.Outcome, whoCanWrite.Outcome));
        Assert.Empty(await RulesAsync(lake));
        Assert.Empty(await RulesAsync(theirs));
    }

    [PostgresFact]
    public async Task ApplyRules_TheSameProposalTwice_IsWrittenOnce()
    {
        var host = await HostAsync();
        var house = await HouseWithGapsAsync(host);
        var request = new CalendarRuleRequest([house], Today, Today.AddDays(18), CalendarRuleMode.FillGaps);
        var gaps = Rules("fillGaps", Today, Today.AddDays(18), house);
        var seen = await ProposalAsync(host, gaps);

        var (first, second) = await InOrgAsync(host.OrgId, async services =>
        {
            var rules = services.GetRequiredService<ICalendarRuleProposalService>();
            var scope = new HostScope(host.OrgId);
            return (await rules.ApplyAsync(scope, request, seen, host.UserId, CancellationToken.None), await rules.ApplyAsync(scope, request, seen, host.UserId, CancellationToken.None));
        });
        var again = await CallAsync(host, Apply, With(gaps, "proposal", seen), dryRun: true);

        Assert.Equal((CalendarProposalOutcome.Applied, CalendarProposalOutcome.AlreadyApplied), (first.Outcome, second.Outcome));
        Assert.Equal((AgentStepOutcome.Rejected, CalendarRuleToolCodes.AlreadyApplied), (again.Outcome, again.ReasonCode));
        Assert.Equal(4, (await MinimumsAsync(house)).Count);
        Assert.Equal(2, await FromDbAsync(db => db.CalendarChangeProcesses.IgnoreQueryFilters().CountAsync(process => process.OrgId == host.OrgId)));
    }

    [PostgresFact]
    public async Task Channels_SayWhoReceivesTheRulesAndWhoHasToBeUpdatedByHand()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        await OnICalAsync(host, house, ICalFeedChannel.Airbnb);
        var close = Rules("closeArrivals", Monday, Monday, house);

        var proposed = await CallAsync(host, Propose, close);
        var asked = await CallAsync(host, Apply, With(close, "proposal", Text(proposed.Output, "proposal")), dryRun: true);

        var byHand = Assert.Single(proposed.Output!.Value.GetProperty("houses")[0].GetProperty("channels").EnumerateArray(), channel => !channel.GetProperty("receivesRules").GetBoolean());
        Assert.Equal(("Airbnb", "calendarOnly"), (Text(byHand, "name"), Text(byHand, "way")));
        Assert.Equal("Airbnb", asked.Confirmation!.Facts!["byHand"]);
    }

    [PostgresFact]
    public async Task Channels_OfAHouseWhereNothingChanges_AreNotLeftToUpdateByHand()
    {
        var host = await HostAsync();
        var withGaps = await HouseWithGapsAsync(host);
        var withoutGaps = await HouseAsync(host, "Casa Lago TEST");
        await OnICalAsync(host, withGaps, ICalFeedChannel.Airbnb);
        await OnICalAsync(host, withoutGaps, ICalFeedChannel.BookingCom);
        var gaps = Rules("fillGaps", Today, Today.AddDays(18), withGaps, withoutGaps);

        var proposed = await CallAsync(host, Propose, gaps);
        var asked = await CallAsync(host, Apply, With(gaps, "proposal", Text(proposed.Output, "proposal")), dryRun: true);

        Assert.Equal(("Casa Mare TEST", "Airbnb"), (asked.Confirmation!.Facts!["houses"], asked.Confirmation.Facts["byHand"]));
        Assert.Equal([true, false], proposed.Output!.Value.GetProperty("houses").EnumerateArray().Select(house => house.TryGetProperty("channels", out _)));
    }

    [PostgresFact]
    public async Task ApplyRules_WithTheProposalOfTheOppositeChange_NeverSaysItWasAlreadyDone()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var closing = await ProposalAsync(host, Rules("closeArrivals", Monday, Monday, house));
        await RuleAsync(host, house, Monday, new DayRuleValues(ClosedToArrival: true));

        var closed = await CallAsync(host, Apply, With(Rules("closeArrivals", Monday, Monday, house), "proposal", closing), dryRun: true);
        var opened = await CallAsync(host, Apply, With(Rules("openArrivals", Monday, Monday, house), "proposal", closing), dryRun: true);

        Assert.Equal((AgentStepOutcome.Rejected, CalendarRuleToolCodes.AlreadyApplied), (closed.Outcome, closed.ReasonCode));
        Assert.Equal((AgentStepOutcome.Rejected, CalendarRuleToolCodes.Changed, 1), (opened.Outcome, opened.ReasonCode, Number(opened.Output, "changedNights")));
    }

    [PostgresTheory]
    [InlineData(true, false, true, "Booking.com channelManager True, Airbnb calendarOnly False")]
    [InlineData(true, true, true, "Booking.com channelManager False, Airbnb calendarOnly False")]
    [InlineData(true, false, false, "channel manager channelManager True, Airbnb calendarOnly False, Booking.com calendarOnly False")]
    [InlineData(false, false, true, "Booking.com channelManager False, Airbnb calendarOnly False")]
    public async Task Channels_OnTheChannelManager_ReceiveAChangeOnlyWithTheModuleAndARoom(bool hasModule, bool roomNotChosen, bool listed, string channels)
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        if (!hasModule)
            await WithoutModuleAsync(host, CommercialAddon.Channels);
        await InDbAsync(async db =>
        {
            db.PropertyICalFeeds.AddRange(new[] { ICalFeedChannel.Airbnb, ICalFeedChannel.BookingCom }.Select(channel => new PropertyICalFeed { OrgId = host.OrgId, PropertyId = house, Channel = channel }));
            await db.SaveChangesAsync();
        });
        var change = new CalendarChangeRequest([house], Monday, Monday, null, new DayRulePatch(ClosedToArrival: FieldPatch<bool>.Set(true)));
        var calendar = new Mock<ICalendarChangeService>();
        calendar.Setup(changes => changes.PreviewAsync(It.IsAny<HostScope>(), change, It.IsAny<CancellationToken>())).ReturnsAsync(new CalendarChangePreview(
            [new CalendarChangePreviewProperty(house, "Casa Mare TEST", Mirrored: true, 1, 1, 0, 0, 0, [], 0)], 1, 1, 0, 0, 0, 0,
            roomNotChosen ? [new CalendarChangeWarning(CalendarPushErrorCodes.RoomNotChosenWarning, house)] : []));
        var listings = new Mock<IListingStatusService>();
        listings.Setup(status => status.GetSummaryAsync(It.IsAny<HostScope>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(listed ? [new ListingPropertySummary(house, default, SyncAlert: false, ["booking_xml"])] : []);

        var reach = await FromDbAsync(async db => await new CalendarChannelReader(db, calendar.Object, listings.Object, World.Services.GetRequiredService<IConfiguration>()).OfAsync(
            new HostScope(host.OrgId), await db.Properties.AsNoTracking().Where(property => property.Id == house).ToListAsync(), _ => change, CancellationToken.None));

        var portals = reach[house].Channels.Where(channel => channel.Way != CalendarChannelWay.Direct)
            .Select(channel => $"{channel.Name} {JsonNamingPolicy.CamelCase.ConvertName(channel.Way.ToString())} {channel.Receives}");
        Assert.Equal(channels.Split(", ").Order(StringComparer.Ordinal), portals.Order(StringComparer.Ordinal));
        Assert.Equal(roomNotChosen, reach[house].RoomNotChosen);
    }

    [PostgresFact]
    public async Task ArchivedHouse_IsNotFound_AndADayOutOfTheCalendarIsRefused()
    {
        var host = await HostAsync();
        var (archived, house) = (await HouseAsync(host, "Casa Archiviata TEST"), await HouseAsync(host, "Casa Mare TEST"));
        await InDbAsync(db => db.Properties.IgnoreQueryFilters().Where(row => row.Id == archived).ExecuteUpdateAsync(set => set.SetProperty(row => row.ArchivedAt, DateTime.UtcNow)));
        var last = DateOnly.MaxValue;

        Assert.Equal(ManualBlockErrorCodes.PropertyNotFound, (await CallAsync(host, Propose, Rules("closeArrivals", Monday, Monday, archived))).ReasonCode);
        Assert.Equal(DayRuleErrorCodes.RangeInvalid, (await CallAsync(host, Propose, Rules("fillGaps", last, last, house))).ReasonCode);
        Assert.Equal(AgentReasons.ToolInputInvalid, (await CallAsync(host, Outlook, new { from = last, to = last, propertyIds = new[] { house } })).ReasonCode);
    }

    [PostgresFact]
    public async Task CalendarThatMovesWhileThePortalsAreAsked_IsNotWritten()
    {
        var calendar = new Mock<ICalendarChangeService>(MockBehavior.Strict);
        var house = Guid.NewGuid();
        CalendarProposalMark Now(string minimum) => CalendarProposalMark.Of([(house, new[] { (Monday, minimum, "2") }.AsEnumerable())]);
        var seen = Now("3");

        var outcome = await FromDbAsync(db => new CalendarProposalWriter(db, calendar.Object).WriteAsync(
            new HostScope(Guid.NewGuid()), seen, () => Task.FromResult(Now("5")), seen.ToString(),
            [new CalendarChangeRequest([house], Monday, Monday, null, new DayRulePatch(MinNights: FieldPatch<int>.Set(2)))], "auth0|test", CancellationToken.None));

        Assert.Equal(CalendarProposalOutcome.Changed, outcome);
    }

    [PostgresFact]
    public async Task TenHousesWithManyGaps_FitInWhatTheAiCanRead()
    {
        var host = await HostAsync();
        var houses = new List<Guid>();
        for (var i = 0; i < CalendarProposalLimits.MaxHouses; i++)
        {
            var house = await HouseAsync(host, $"Casa dal nome molto lungo per occupare tutto lo spazio che un nome può occupare numero {i} TEST", 100m + i, minNights: 4);
            for (var day = 1; day < 28; day += 3)
                await StayAsync(host, house, Today.AddDays(day), 1);
            houses.Add(house);
        }

        var proposed = await CallAsync(host, Propose, Rules("fillGaps", Today, Today.AddDays(60), [.. houses]));
        var seen = await CallAsync(host, Outlook, new { from = Today, to = Today.AddDays(60), propertyIds = houses });

        Assert.Equal((AgentStepOutcome.Ok, CalendarRuleToolCodes.Proposed, AgentStepOutcome.Ok), (proposed.Outcome, proposed.ReasonCode, seen.Outcome));
        Assert.InRange(proposed.Output!.Value.GetRawText().Length, 1, AgentStepPrompt.MaxResultLength);
        Assert.InRange(seen.Output!.Value.GetRawText().Length, 1, AgentStepPrompt.MaxResultLength);
        Assert.Equal(10, seen.Output!.Value.GetProperty("cite").EnumerateObject().Count());
    }

    private static PersonPlan Yes(string question) => new PersonPlan().Says(question, PersonPlan.Yes);

    private static string Euro(decimal amount) => AgentAmounts.Format(amount, "EUR");

    private static Dictionary<string, object> Rules(string how, DateOnly from, DateOnly to, params Guid[] houses) =>
        new() { ["propertyIds"] = houses, ["from"] = from, ["to"] = to, ["how"] = how };

    private static Dictionary<string, object> With(Dictionary<string, object> input, string name, object value) => new(input) { [name] = value };

    private static string Text(JsonElement? from, string name) => from!.Value.GetProperty(name).GetString()!;

    private static int Number(JsonElement? from, string name) => from!.Value.GetProperty(name).GetInt32();

    private static List<string> Names(AgentToolResult outlook) => [.. outlook.Output!.Value.GetProperty("houses").EnumerateArray().Select(house => Text(house, "name"))];

    private static void AssertApplied(WorkDone work) =>
        Assert.True(work.Run.Status == AgentRunStatus.Done && work.Did(Apply, CalendarRuleToolCodes.Applied), work.Story);

    // The stays of the test houses are of a guest with this name and an address of this kind.
    private static void AssertNoGuest(JsonElement output) => AssertNoGuest(output.GetRawText());

    private static void AssertNoGuest(string read)
    {
        Assert.DoesNotContain("Verdi", read, StringComparison.Ordinal);
        Assert.DoesNotContain("@example.com", read, StringComparison.Ordinal);
    }

    // Two free nights before the next stay and two between two stays: with a minimum of three nobody can book them.
    private async Task<Guid> HouseWithGapsAsync(Host host, int minNights = 3)
    {
        var house = await HouseAsync(host, "Casa Mare TEST", minNights: minNights);
        await StayAsync(host, house, Today.AddDays(2), 3);
        await StayAsync(host, house, Today.AddDays(7), 3);
        return house;
    }

    private async Task<string> ProposalAsync(Host host, Dictionary<string, object> input) => Text((await CallAsync(host, Propose, input)).Output, "proposal");

    private Task<List<PropertyDayRule>> RulesAsync(Guid house, DateOnly? from = null) => FromDbAsync(db => db.PropertyDayRules.IgnoreQueryFilters().AsNoTracking()
        .Where(rule => rule.PropertyId == house && (from == null || rule.StayDate >= from)).OrderBy(rule => rule.StayDate).ToListAsync());

    private async Task<List<(DateOnly Night, int Minimum)>> MinimumsAsync(Guid house) =>
        [.. (await RulesAsync(house)).Where(rule => rule.MinNights is not null).Select(rule => (rule.StayDate, rule.MinNights!.Value))];
}
