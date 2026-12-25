using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Regulatory;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Regulatory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Compliance;

[Collection(ComplianceCollection.Name)]
public class ComplianceToolsPostgresTests(ComplianceWorld world) : ComplianceTestBase(world)
{
    public static TheoryData<string> Cases() => [.. ComplianceCases.All.Select(c => c.Name)];

    [PostgresTheory]
    [MemberData(nameof(Cases))]
    public async Task Evening_SaysWhatIsProvenAndPutsTheRestInTheHandsOfAPerson(string name)
    {
        var of = ComplianceCases.All.Single(c => c.Name == name);
        var host = await HostAsync();
        var (houses, stays) = await SeedAsync(host, of);

        var (_, compared) = await EveningAsync(host);

        var review = await ReviewAsync(host);
        var found = review.Arrivals.ToDictionary(a => a.BookingId);
        for (var i = 0; i < stays.Count; i++)
        {
            var expected = of.Stays[i].Expected;
            Assert.Equal(expected is not null, found.ContainsKey(stays[i].Id));
            if (expected is null)
                continue;

            var arrival = found[stays[i].Id];
            Assert.Equal(expected, new Verdict(arrival.State, arrival.Code));
            Assert.Equal(expected.State == ComplianceReviewState.Proven, arrival.ProofFiled);
        }

        var problems = review.Problems.Where(p => !p.IsIstat).ToList();
        Assert.Equal(of.Problems, problems.Count);
        Assert.Equal(problems.Count > 0, compared.GetProperty("arrivals").GetProperty("toCheck").GetInt32() > 0);
        Assert.Equal(problems.Count == 0, await CheckAsync(host, ComplianceProvenCheck.Name));
        Assert.True(await CheckAsync(host, ComplianceAccountedCheck.Name));
        Assert.All(problems, problem => AssertSaidInBothLanguages(problem, review.Today));
        Assert.DoesNotContain("Verdi", compared.GetRawText(), StringComparison.Ordinal);
        Assert.All(houses.Where(h => h.AccountKey is not null), house => Assert.Subset(new HashSet<string> { "GenerateToken", "Ricevuta" }, World.Portal.Operations(house.User).ToHashSet()));

        // The evening after an evening like this one does nothing twice.
        var (proofs, todos) = (await ProofsAsync(host), (await TodosAsync(host)).Select(t => t.Id).Order().ToList());
        var (_, again) = await EveningAsync(host);
        Assert.Equal((0, 0), (again.GetProperty("raised").GetInt32(), again.GetProperty("closed").GetInt32()));
        Assert.Equal(proofs, await ProofsAsync(host));
        Assert.Equal(todos, (await TodosAsync(host)).Select(t => t.Id).Order());
        if (of.Account == AccountKind.Refused)
            Assert.Equal(1, World.Portal.Logins(houses[0].User));
    }

    [PostgresFact]
    public async Task Attach_OneReceiptCoversAllItsHousesWithOneProof()
    {
        var host = await HostAsync();
        var first = await HouseAsync(host);
        var second = await HouseAsync(host, first);
        var stays = new[] { await StayAsync(first, 2, 2, Sent.ByHand), await StayAsync(second, 2, 3, Sent.ByCasaZen) };
        Receipt(first, 2, 5);

        var (filed, _) = await EveningAsync(host);

        Assert.Equal((1, 1, 2), (filed.GetProperty("receipts").GetInt32(), filed.GetProperty("filed").GetInt32(), filed.GetProperty("stays").GetInt32()));
        Assert.Equal(1, await ProofsAsync(host));
        // One login for the whole account. Who sends by hand may do it the day after too, so that day is asked for as well.
        Assert.Equal((1, 2), (World.Portal.Logins(first.User), World.Portal.Downloads(first.User)));
        var cockpit = await InOrgAsync(host.OrgId, services => services.GetRequiredService<IComplianceStatusService>().EvaluateAsync(new HostScope(host.OrgId), CancellationToken.None));
        Assert.All(stays, stay =>
            Assert.Equal(ComplianceLight.Green, cockpit.Items.Single(i => i.BookingId == stay.Id && i.Kind == ComplianceItemKind.Alloggiati).Verdict.Light));
    }

    [PostgresFact]
    public async Task Attach_AReceiptChangedInTheArchiveIsNotFiled()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, 2);
        await CallAsync(host, "alloggiati.receipt.fetch");
        await Factory.WithDbAsync(db => db.AlloggiatiReceipts.IgnoreQueryFilters().Where(r => r.AccountKey == house.AccountKey)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ContentHash, new string('A', 64))));

        await DoneAsync(host, "compliance.proof.attach");
        await DoneAsync(host, "compliance.reconcile");

        Assert.Equal(0, await ProofsAsync(host));
        Assert.Equal(LedgerCodes.ReceiptUnreadable, Assert.Single((await ReviewAsync(host)).Arrivals).Code);
    }

    [PostgresFact]
    public async Task Fetch_GoesOnFromWhereItStopped_AndAsksForEachDayOnce()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        for (var daysAgo = 2; daysAgo <= 13; daysAgo++)
            await StayAsync(house, daysAgo, 2, Sent.ByCasaZen);
        Receipt(house, 13, 2);
        Receipt(house, 3, 2);

        var first = await DoneAsync(host, "alloggiati.receipt.fetch");
        var second = await DoneAsync(host, "alloggiati.receipt.fetch", new { after = first.GetProperty("next").GetString() });

        Assert.Equal((1, 7), (first.GetProperty("downloaded").GetInt32(), first.GetProperty("missing").GetInt32()));
        Assert.Equal((1, 3), (second.GetProperty("downloaded").GetInt32(), second.GetProperty("missing").GetInt32()));
        Assert.False(second.TryGetProperty("next", out _));
        Assert.Equal(12, World.Portal.Downloads(house.User));
    }

    [PostgresFact]
    public async Task Fetch_InATrialAsksThePortalNothing()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);

        var trial = await CallAsync(host, "alloggiati.receipt.fetch", dryRun: true);
        var compared = await CallAsync(host, "compliance.reconcile", dryRun: true);

        Assert.Equal((AgentStepOutcome.Ok, AgentStepOutcome.Ok), (trial.Outcome, compared.Outcome));
        Assert.Equal(0, World.Portal.Logins(house.User));
        Assert.Empty(await TodosAsync(host));
        Assert.Null(await CheckAsync(host, ComplianceAccountedCheck.Name, dryRun: true));
        Assert.False(await CheckAsync(host, ComplianceAccountedCheck.Name));
    }

    [PostgresFact]
    public async Task Fetch_APortalThatDoesNotAnswerIsAPassingFault()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        World.Portal.Silent[house.User] = true;

        var result = await CallAsync(host, "alloggiati.receipt.fetch");

        Assert.Equal((AgentStepOutcome.Failed, AgentReasons.ToolUnavailable), (result.Outcome, result.ReasonCode));
        Assert.Null(await LastVerificationAsync(house));
    }

    [PostgresFact]
    public async Task Fetch_ARefusedAccountDoesNotStopTheOthers()
    {
        var host = await HostAsync();
        var refused = await HouseAsync(host);
        var good = await HouseAsync(host);
        await StayAsync(refused, 3, 2, Sent.ByHand);
        await StayAsync(good, 2, 2, Sent.ByHand);
        Receipt(good, 2, 2);
        World.Portal.Refuses[refused.User] = true;

        var part = await DoneAsync(host, "alloggiati.receipt.fetch");
        await DoneAsync(host, "alloggiati.receipt.fetch");

        Assert.Equal((1, 1), (part.GetProperty("downloaded").GetInt32(), part.GetProperty("accountsRefused").GetInt32()));
        Assert.Equal((1, 0), (World.Portal.Logins(refused.User), World.Portal.Downloads(refused.User)));
        Assert.False(await LastVerificationAsync(refused));
    }

    [PostgresFact]
    public async Task Reconcile_ASolvedProblemClosesItsActivity()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, 3);
        await EveningAsync(host);
        var todo = Assert.Single(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck));
        Assert.Equal((host.OwnerId, ActivityAction.ReviewBooking), (todo.StaffUserId, todo.Action));
        Assert.Contains("3 schedine", todo.Reason, StringComparison.Ordinal);

        // The missing guest of the receipt was in a booking entered later.
        await StayAsync(house, 2, 1, Sent.ByHand);
        var (_, compared) = await EveningAsync(host);

        Assert.Equal(1, compared.GetProperty("closed").GetInt32());
        Assert.DoesNotContain(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck));
        Assert.True(await CheckAsync(host, ComplianceProvenCheck.Name));
    }

    [PostgresFact]
    public async Task Reconcile_AReceiptAboutToExpireIsUrgentAndSaysUntilWhen()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 25, 2, Sent.ByHand);
        Receipt(house, 25, 4);

        await EveningAsync(host);

        var todo = Assert.Single(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck));
        Assert.Equal(ActivityUrgency.High, todo.Urgency);
        Assert.Contains("25/01/2027", todo.Reason, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Tools_SeeOnlyTheHousesOfTheFlowAndOfThePerson()
    {
        var host = await HostAsync();
        var other = await HostAsync();
        var mine = await HouseAsync(host);
        var hidden = await HouseAsync(host);
        var foreign = await HouseAsync(other);
        await StayAsync(mine, 3, 2, Sent.Not);
        await StayAsync(hidden, 3, 2, Sent.Not);
        await StayAsync(foreign, 3, 2, Sent.Not);
        var collaborator = await OrgTeamHttp.AddMemberAsync(Factory, host.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await Factory.WithDbAsync(async db =>
        {
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaborator)).PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = host.OrgId, UserId = collaborator, PropertyId = mine.Id });
            await db.SaveChangesAsync();
        });

        var all = await DoneAsync(host, "compliance.expected");
        var ofFlow = await DoneAsync(host, "compliance.expected", houses: [mine.Id]);
        var ofPerson = await CallAsync(host, "compliance.expected", userId: collaborator);
        var outside = await CallAsync(host, "compliance.expected", new { propertyId = foreign.Id });

        Assert.Equal((2, 1), (all.GetProperty("problemsTotal").GetInt32(), ofFlow.GetProperty("problemsTotal").GetInt32()));
        Assert.Equal(mine.Id, ofFlow.GetProperty("problems")[0].GetProperty("propertyId").GetGuid());
        Assert.Equal(AgentStepOutcome.Ok, ofPerson.Outcome);
        Assert.Equal(mine.Id, Assert.Single(ofPerson.Output!.Value.GetProperty("problems").EnumerateArray()).GetProperty("propertyId").GetGuid());
        Assert.Equal(AgentReasons.ToolOutOfScope, outside.ReasonCode);

        await DoneAsync(host, "compliance.reconcile", houses: [mine.Id]);
        Assert.True(await CheckAsync(host, ComplianceAccountedCheck.Name, houses: [mine.Id]));
        Assert.False(await CheckAsync(host, ComplianceAccountedCheck.Name));
        Assert.Empty(await TodosAsync(other));
    }

    [PostgresFact]
    public async Task Tools_OfAPersonWhoMaySendNothingChangeNothing()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 3, 2, Sent.Not);
        var collaborator = await OrgTeamHttp.AddMemberAsync(Factory, host.OrgId, OrgRole.Collaborator, ["short-rent"]);

        foreach (var tool in new[] { "alloggiati.receipt.fetch", "compliance.proof.attach", "compliance.reconcile" })
        {
            var refused = await CallAsync(host, tool, userId: collaborator);
            Assert.Equal((AgentStepOutcome.Rejected, AgentReasons.ToolForbidden), (refused.Outcome, refused.ReasonCode));
        }

        Assert.Empty(await TodosAsync(host));
        Assert.Equal(0, World.Portal.Logins(house.User));
    }

    [PostgresTheory]
    [InlineData("rejected", ComplianceReviewCodes.IstatRefused)]
    [InlineData("partial", ComplianceReviewCodes.IstatPartial)]
    [InlineData("unknown", ComplianceReviewCodes.IstatNoAnswer)]
    [InlineData("sending", ComplianceReviewCodes.IstatNoAnswer)]
    [InlineData("credentials_rejected", ComplianceReviewCodes.IstatCredentialsRefused)]
    public async Task Istat_WhatTheRegionDidNotTakeIsAProblemOfItsHouseAndMonth(string state, string code)
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, comune: ComuneTestData.Como);
        await StayAsync(house, 6, 2, Sent.Not, configure: b => b.Status = BookingStatus.CheckedOut);
        await IstatDayAsync(host, house, daysAgo: 5, state, hoursAgo: 3);
        await IstatDayAsync(host, house, daysAgo: 4, "accepted", hoursAgo: 3);

        var outcome = await DoneAsync(host, "istat.outcome.fetch", new { month = "2027-01" });
        await DoneAsync(host, "compliance.reconcile");

        var month = Assert.Single(outcome.GetProperty("months").EnumerateArray());
        Assert.Equal((code, "direct", "toCheck"), (month.GetProperty("why").GetString(), month.GetProperty("link").GetString(), month.GetProperty("state").GetString()));
        Assert.Equal("2027-01-15", Assert.Single(month.GetProperty("daysToCheck").EnumerateArray()).GetString());
        var todo = Assert.Single(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.IstatToCheck));
        Assert.Equal((house.Id, ActivityAction.CheckIstat, host.OwnerId), (todo.EntityId, todo.Action, todo.StaffUserId));
        Assert.Contains("gennaio 2027", todo.Reason, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Istat_ASendJustStartedIsNotAProblemYet()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, comune: ComuneTestData.Como);
        await IstatDayAsync(host, house, daysAgo: 1, "sending", hoursAgo: 0);

        Assert.DoesNotContain((await ReviewAsync(host)).Problems, p => p.IsIstat && p.Day.Month == 1);
    }

    [PostgresFact]
    public async Task Istat_ARegionToVerifySaysThatCasaZenDoesNotSend()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, comune: ComuneTestData.Bologna);
        await StayAsync(house, 40, 2, Sent.Not);

        var result = await CallAsync(host, "istat.outcome.fetch");

        Assert.Equal((AgentStepOutcome.Ok, ComplianceAgentCodes.RegionToVerify), (result.Outcome, result.ReasonCode));
        var month = Assert.Single(result.Output!.Value.GetProperty("months").EnumerateArray());
        Assert.Equal(("toVerify", "proven", "2026-12"), (month.GetProperty("link").GetString(), month.GetProperty("state").GetString(), month.GetProperty("month").GetString()));
    }

    // Most regions have no deadline CasaZen knows: the silence of the cockpit must not read as done.
    [PostgresFact]
    public async Task Istat_ARegionWithoutAKnownDeadlineIsStillAskedToAPersonUntilTheProofIsThere()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, comune: ComuneTestData.Bologna, istatProof: false);
        await StayAsync(house, 40, 2, Sent.Not);

        await DoneAsync(host, "compliance.reconcile");

        var month = Assert.Single((await ReviewAsync(host)).IstatMonths);
        Assert.Equal((ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatDeadlineUnknown, IstatLink.ToVerify), (month.State, month.Code, month.Link));
        var todo = Assert.Single(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.IstatToCheck));
        Assert.Equal((house.Id, ActivityAction.CheckIstat, host.OwnerId), (todo.EntityId, todo.Action, todo.StaffUserId));
        Assert.Contains("dicembre 2026", todo.Reason, StringComparison.Ordinal);

        await FileIstatAsync(host, house.Id);
        await DoneAsync(host, "compliance.reconcile");

        Assert.Empty((await ReviewAsync(host)).Problems);
        Assert.DoesNotContain(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.IstatToCheck));
    }

    [PostgresFact]
    public async Task Istat_LastMonthWithoutAProofIsAskedToAPerson()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, comune: ComuneTestData.Como, istatProof: false);
        await StayAsync(house, 40, 2, Sent.Not);

        await DoneAsync(host, "compliance.reconcile");

        var month = Assert.Single((await ReviewAsync(host)).IstatMonths, m => m.PropertyId == house.Id && m.Month == new DateOnly(2026, 12, 1));
        Assert.Equal((ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatMissing), (month.State, month.Code));
        Assert.Contains(await TodosAsync(host), t => t.Action == ActivityAction.UploadIstatProof && t.EntityId == house.Id && t.StaffUserId == host.OwnerId);
    }

    [PostgresFact]
    public async Task Review_AHouseInAnotherTimeZoneArrivesInItsOwnDay()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await Factory.WithDbAsync(db => db.Properties.IgnoreQueryFilters().Where(p => p.Id == house.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.Timezone, "America/New_York")));
        var stay = await StayAsync(house, -1, 2, Sent.Not);
        World.Clock.SetUtcNow(new DateTimeOffset(2027, 1, 20, 23, 30, 0, TimeSpan.Zero));

        Assert.DoesNotContain((await ReviewAsync(host)).Arrivals, a => a.BookingId == stay.Id);

        World.Clock.SetUtcNow(new DateTimeOffset(2027, 1, 21, 6, 0, 0, TimeSpan.Zero));
        Assert.Contains((await ReviewAsync(host)).Arrivals, a => a.BookingId == stay.Id);
    }

    private async Task<(List<House> Houses, List<Booking> Stays)> SeedAsync(Host host, ComplianceCase of)
    {
        var houses = new List<House>();
        for (var i = 0; i <= of.Stays.Max(s => s.House); i++)
            houses.Add(await HouseAsync(host, of.Account == AccountKind.OneEach ? null : houses.FirstOrDefault(), of.Account != AccountKind.None));

        var stays = new List<Booking>();
        foreach (var stay in of.Stays)
        {
            stays.Add(await StayAsync(houses[stay.House], stay.DaysAgo, stay.Guests, stay.Sent, stay.SentGuests, stay.SentDaysAgo, booking =>
            {
                booking.Status = stay.Fate == StayFate.Cancelled ? BookingStatus.Cancelled : BookingStatus.Confirmed;
                booking.NoShowAt = stay.Fate == StayFate.NoShow ? ComplianceWorld.Evening.UtcDateTime.AddDays(-1) : null;
            }));
            if (of.FiledByHand)
                await FileByHandAsync(host, houses[stay.House], stay.DaysAgo, stay.Guests);
        }

        foreach (var (daysAgo, says) in of.Receipts)
        {
            var day = ComplianceWorld.Today.AddDays(-daysAgo);
            var date = (says == "@" ? day.AddDays(1) : day).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            World.Portal.Has(houses[0].User, day, AlloggiatiReceiptPdf.Of(date, says switch { "?" => "tante", "@" => "2", _ => says }));
        }

        if (of.Account == AccountKind.Refused)
            World.Portal.Refuses[houses[0].User] = true;
        if (of.Account == AccountKind.Silent)
            World.Portal.Silent[houses[0].User] = true;
        return (houses, stays);
    }

    private Task<bool> FileByHandAsync(Host host, House house, int daysAgo, int count) => InOrgAsync(host.OrgId, async services =>
    {
        var day = ComplianceWorld.Today.AddDays(-daysAgo);
        using var content = new MemoryStream(AlloggiatiReceiptPdf.Of(day, count));
        await services.GetRequiredService<IComplianceArchiveService>().UploadProofAsync(
            new HostScope(host.OrgId), new UploadComplianceProofRequest(house.Id, ManualProofKind.AlloggiatiReceipt, day, host.OwnerId), content, CancellationToken.None);
        return true;
    });

    private Task IstatDayAsync(Host host, House house, int daysAgo, string state, int hoursAgo)
    {
        var day = ComplianceWorld.Today.AddDays(-daysAgo);
        var at = ComplianceWorld.Evening.UtcDateTime.AddHours(-hoursAgo);
        return Factory.WithDbAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Ross1000Days" ("OrgId","PropertyId","Day","Hash","State","RecordKeys","UpdatedAt")
            VALUES ({host.OrgId}, {house.Id}, {day}, {"test"}, {state}, '[]', {at})
            """));
    }

    private async Task<bool?> LastVerificationAsync(House house)
    {
        bool? ok = null;
        await Factory.WithDbAsync(async db => ok = await db.PropertyQuesturaCredentials.IgnoreQueryFilters().Where(c => c.PropertyId == house.Id).Select(c => c.LastVerificationOk).SingleAsync());
        return ok;
    }

    private static void AssertSaidInBothLanguages(ReviewProblem problem, DateOnly today)
    {
        var (italian, english) = (ComplianceReviewTexts.Of(problem, today, ComplianceReviewTexts.CultureOf("it")), ComplianceReviewTexts.Of(problem, today, ComplianceReviewTexts.CultureOf("en")));
        Assert.NotEqual(italian, english);
        Assert.DoesNotContain("{", italian + english, StringComparison.Ordinal);
    }
}
