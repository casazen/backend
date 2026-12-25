using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Ross1000;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Compliance;

/// <summary>The ISTAT month of December, from the house to the region: which way it takes, what it does when that way is closed, and that it leaves once.</summary>
[Collection(ComplianceCollection.Name)]
public class IstatMonthPostgresTests(ComplianceWorld world) : ComplianceTestBase(world)
{
    private const string Owner = "PropertyOwner,PropertyManager";

    private const string Report = "/api/agents/reports/istat-month";

    private static readonly DateOnly December = new(2026, 12, 1);

    [PostgresFact]
    public async Task Direct_SendsEveryDayOnceAfterTheYes()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, ComuneTestData.Como, direct: true, site: new RegionSite());

        var runId = await StartAsync(host);
        var asked = await RunAsync(host, runId);

        Assert.Equal(AgentRunStatus.WaitingPerson, asked.Status);
        var question = await AskedAsync(runId);
        Assert.Equal(
            (IstatMonthCodes.AskDirect, "dicembre 2026", "2", "2", "6", "31"),
            (question.Code, question.Facts["period"], question.Facts["arrivals"], question.Facts["departures"], question.Facts["nights"], question.Facts["usualDays"]));
        Assert.Empty(World.Region.DaysOf(StructureOf(house)));

        var done = await ApproveAsync(host, runId);

        Assert.True(done.Status == AgentRunStatus.Done, $"{done.Status} {done.StatusCode}");
        Assert.Equal((1, 0), (SentBy(done), LeftBy(done)));
        Assert.Equal(Enumerable.Range(1, 31).Select(day => $"202612{day:00}"), World.Region.DaysOf(StructureOf(house)));
        Assert.Equal(0, World.Sites[house.Id].Sends);
        Assert.DoesNotContain(await TodosAsync(host), IsAboutIstat);
        Assert.Equal(ComplianceSender.CasaZen, Assert.Single(await SendsAsync(host)).Sender);

        var again = await RunAsync(host, await StartAsync(host));
        Assert.Equal(AgentRunStatus.Done, again.Status);
        Assert.Equal(AgentStepOutcome.Skipped, Assert.Single(await StepsAsync(again.Id), step => step.StepKey == IstatMonthFlow.SendStep).Outcome);
        Assert.Equal(31, World.Region.DaysOf(StructureOf(house)).Count);
    }

    [PostgresFact]
    public async Task Direct_WhenTheRegionRefusesTheCredentials_GoesOnFromTheSiteWithItsOwnYes()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, ComuneTestData.Como, direct: true, site: new RegionSite());
        World.Region.Moods[StructureOf(house)] = RegionMood.RefusesTheCredentials;
        var runId = await StartAsync(host);
        await RunAsync(host, runId);

        var asked = await ApproveAsync(host, runId);

        Assert.Equal((AgentRunStatus.WaitingPerson, IstatMonthCodes.AskSite), (asked.Status, (await AskedAsync(runId)).Code));
        Assert.Equal(0, World.Sites[house.Id].Sends);
        Assert.Single(World.Region.DaysOf(StructureOf(house)));

        var done = await ApproveAsync(host, runId);

        Assert.Equal((AgentRunStatus.Done, 1, 0), (done.Status, SentBy(done), LeftBy(done)));
        Assert.Equal(1, World.Sites[house.Id].Sends);
        Assert.Single(World.Region.DaysOf(StructureOf(house)));
        Assert.Equal(1, await IstatProofsAsync(host));
    }

    [PostgresTheory]
    [InlineData(RegionMood.Refuses)]
    [InlineData(RegionMood.DoesNotAnswer)]
    public async Task Direct_WhenSomethingMayHaveArrived_StopsForAPersonAndNeverTriesAnotherWay(RegionMood mood)
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, ComuneTestData.Como, direct: true, site: new RegionSite());
        World.Region.Moods[StructureOf(house)] = mood;
        var runId = await StartAsync(host);
        await RunAsync(host, runId);

        var run = await ApproveAsync(host, runId);
        var sent = World.Region.DaysOf(StructureOf(house));

        Assert.Equal((AgentRunStatus.Done, 0, 1), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Equal(sent.Distinct().Count(), sent.Count);
        Assert.Equal(host.OwnerId, Assert.Single(await TodosAsync(host), IsAboutIstat).StaffUserId);
        var again = await RunAsync(host, await StartAsync(host));
        Assert.Equal(AgentRunStatus.Done, again.Status);
        Assert.Equal(sent, World.Region.DaysOf(StructureOf(house)));
        Assert.Equal(0, World.Sites[house.Id].Sends);
        Assert.Single(await TodosAsync(host), IsAboutIstat);
    }

    [PostgresFact]
    public async Task Site_OneYesForItsHouses_FilesEachReceiptOnItsHouseAndMonth()
    {
        var host = await HostAsync();
        var first = await OpenHouseAsync(host, name: "Casa Uno TEST", site: new RegionSite());
        var second = await OpenHouseAsync(host, name: "Casa Due TEST", site: new RegionSite(), guests: 3);

        var runId = await StartAsync(host);
        await RunAsync(host, runId);
        var question = await AskedAsync(runId);
        Assert.Equal((IstatMonthCodes.AskSite, "Casa Due TEST, Casa Uno TEST", "5", "15"), (question.Code, question.Facts["houses"], question.Facts["arrivals"], question.Facts["nights"]));
        Assert.Equal("Sito della Regione di prova", question.Facts["portal"]);
        Assert.Equal((0, 0), (World.Sites[first.Id].Sends, World.Sites[second.Id].Sends));

        var done = await ApproveAsync(host, runId);

        Assert.Equal((AgentRunStatus.Done, 2, 0), (done.Status, SentBy(done), LeftBy(done)));
        Assert.Equal((1, 1), (World.Sites[first.Id].Sends, World.Sites[second.Id].Sends));
        await Factory.WithDbAsync(async db =>
        {
            var proofs = await db.ManualComplianceProofs.IgnoreQueryFilters().Where(p => p.OrgId == host.OrgId).ToListAsync();
            Assert.Equal(new[] { first.Id, second.Id }.Order(), proofs.Select(p => p.PropertyId).Order());
            Assert.All(proofs, proof => Assert.Equal((ManualProofKind.IstatProof, December), (proof.Kind, proof.Day)));
        });
        Assert.All((await ReviewAsync(host)).IstatMonths.Where(m => m.Month == December), month => Assert.Equal(ComplianceReviewState.Proven, month.State));
        Assert.DoesNotContain(await TodosAsync(host), IsAboutIstat);
        Assert.Equal(2, (await SendsAsync(host)).Count);

        var again = await RunAsync(host, await StartAsync(host));
        Assert.Equal(AgentRunStatus.Done, again.Status);
        Assert.Equal((1, 1), (World.Sites[first.Id].Sends, World.Sites[second.Id].Sends));
    }

    [PostgresFact]
    public async Task Person_WhenNoWayIsOpen_FindsTheReasonTheNumbersAndTheFile()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host);

        var run = await RunAsync(host, await StartAsync(host));

        Assert.True(run.Status == AgentRunStatus.Done, $"{run.Status} {run.StatusCode}");
        Assert.Equal((0, 1), (SentBy(run), LeftBy(run)));
        var todo = Assert.Single(await TodosAsync(host), IsAboutIstat);
        Assert.Equal((house.Id, ActivityAction.CheckIstat, host.OwnerId), (todo.EntityId, todo.Action, todo.StaffUserId));
        Assert.StartsWith("ISTAT di dicembre 2026: CasaZen non può inviarlo da sola.", todo.Reason, StringComparison.Ordinal);
        Assert.Contains("CasaZen non sa ancora usare il sito della tua Regione.", todo.Reason, StringComparison.Ordinal);
        Assert.Contains("arrivi 2, partenze 2, presenze 6", todo.Reason, StringComparison.Ordinal);
        Assert.Contains((await StepsAsync(run.Id)).SelectMany(step => step.EvidenceJson is { } said ? Json(said).EnumerateArray().Select(e => e.GetProperty("reference").GetString()) : []), url => url!.StartsWith(Report, StringComparison.Ordinal));

        await RunAsync(host, await StartAsync(host));
        Assert.Equal(todo.Id, Assert.Single(await TodosAsync(host), IsAboutIstat).Id);
    }

    [PostgresFact]
    public async Task Lombardia_ACardToVerifyThatOnlyReadsSendsNothingAndSaysWhy()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, ComuneTestData.Milano);

        var plan = Assert.Single(await PlanAsync(host));
        var refused = await InOrgAsync(host.OrgId, services => services.GetRequiredService<IIstatSite>().SendAsync(
            new IstatSiteWork(host.OrgId, null, house.Id, December, plan.Totals), "ross1000-lombardia", CancellationToken.None));
        var run = await RunAsync(host, await StartAsync(host));

        Assert.Equal((IstatRoute.Person, IstatBlockCodes.DirectToVerify, IstatBlockCodes.SiteToVerifyReadOnly, false), (plan.Route, plan.DirectBlock, plan.SiteBlock, plan.CanReadReceipt));
        Assert.Equal((IstatSiteResult.NotDone, PortalReasons.NotVerified), (refused.Result, refused.ReasonCode));
        Assert.Equal((AgentRunStatus.Done, 0, 1), (run.Status, SentBy(run), LeftBy(run)));
        var reason = Assert.Single(await TodosAsync(host), IsAboutIstat).Reason;
        Assert.Contains("Il sito della Regione è ancora da verificare e CasaZen può solo leggerlo: da lì non invia nulla.", reason, StringComparison.Ordinal);
        Assert.Contains("arrivi 2, partenze 2, presenze 6", reason, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData(IstatBlockCodes.SiteNotConnected, "non è collegato per questa casa")]
    [InlineData(IstatBlockCodes.SiteNotAllowed, "senza permettere a CasaZen di inviare")]
    public async Task Site_NotReadyToSend_GoesToAPersonWithoutOpeningIt(string block, string words)
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite { Block = block, ReadsReceipts = false });

        var run = await RunAsync(host, await StartAsync(host));

        Assert.Equal((AgentRunStatus.Done, 0, 1), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Contains(words, Assert.Single(await TodosAsync(host), IsAboutIstat).Reason, StringComparison.Ordinal);
        Assert.Equal((0, 0), (World.Sites[house.Id].Sends, World.Sites[house.Id].Looks));
    }

    [PostgresFact]
    public async Task No_SendsNothingAndLeavesTheMonthToAPerson()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite());
        var runId = await StartAsync(host);
        await RunAsync(host, runId);

        await AnswerAsync(host, runId, AgentAnswerOptions.Reject);
        var run = await RunAsync(host, runId);

        Assert.Equal(0, World.Sites[house.Id].Sends);
        Assert.Empty(await SendsAsync(host));
        Assert.Equal((AgentRunStatus.Done, 0, 1), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Contains("l'invio non è stato confermato", Assert.Single(await TodosAsync(host), IsAboutIstat).Reason, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData("numbers", ComplianceReviewCodes.IstatReceiptDiffers)]
    [InlineData("month", ComplianceReviewCodes.IstatReceiptMissing)]
    [InlineData("unreadable", ComplianceReviewCodes.IstatReceiptMissing)]
    [InlineData("none", ComplianceReviewCodes.IstatReceiptMissing)]
    public async Task Receipt_ThatProvesNothing_IsNeverSaidToBeFineAndTheMonthDoesNotLeaveAgain(string receipt, string code)
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite
        {
            OnSend = work => Task.FromResult(RegionSite.Answer(IstatSiteResult.Sent, PortalReasons.Submitted, receipt switch
            {
                "numbers" => RegionSite.ReceiptOf(work, more: 1),
                "month" => RegionSite.ReceiptOf(work, month: December.AddMonths(-1)),
                "unreadable" => "%PDF-1.4 DOCUMENTO DI TEST"u8.ToArray(),
                _ => null,
            })),
        });
        var runId = await StartAsync(host);
        await RunAsync(host, runId);

        var run = await ApproveAsync(host, runId);

        Assert.Equal((AgentRunStatus.Done, 1), (run.Status, LeftBy(run)));
        var month = Assert.Single((await ReviewAsync(host)).IstatMonths, m => m.Month == December);
        Assert.Equal((ComplianceReviewState.ToCheck, code), (month.State, month.Code));
        Assert.Equal(0, await IstatProofsAsync(host));
        Assert.Equal(host.OwnerId, Assert.Single(await TodosAsync(host), IsAboutIstat).StaffUserId);

        var again = await RunAsync(host, await StartAsync(host));
        Assert.Equal(AgentRunStatus.Done, again.Status);
        Assert.Equal(1, World.Sites[house.Id].Sends);
        Assert.Equal(2, World.Sites[house.Id].Looks);
        Assert.Single(await TodosAsync(host), IsAboutIstat);
    }

    [PostgresFact]
    public async Task Receipt_ThatComesLater_ClosesTheMonthAndItsActivityWithoutSending()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite { OnSend = _ => Task.FromResult(RegionSite.Answer(IstatSiteResult.Sent, PortalReasons.Submitted)) });
        var runId = await StartAsync(host);
        await RunAsync(host, runId);
        await ApproveAsync(host, runId);
        Assert.Single(await TodosAsync(host), IsAboutIstat);

        World.Sites[house.Id].Later = work => RegionSite.ReceiptOf(work);
        var run = await RunAsync(host, await StartAsync(host));

        Assert.Equal((AgentRunStatus.Done, 0), (run.Status, LeftBy(run)));
        Assert.Equal(1, await IstatProofsAsync(host));
        Assert.DoesNotContain(await TodosAsync(host), IsAboutIstat);
        Assert.Equal(1, World.Sites[house.Id].Sends);
        Assert.Equal(ComplianceReviewState.Proven, Assert.Single((await ReviewAsync(host)).IstatMonths, m => m.Month == December).State);
    }

    [PostgresFact]
    public async Task Receipt_OfAMonthAPersonSent_IsFoundWithoutAskingAnything()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite { Block = IstatBlockCodes.SiteNotAllowed, Later = work => RegionSite.ReceiptOf(work) });

        var run = await RunAsync(host, await StartAsync(host));

        Assert.Equal((AgentRunStatus.Done, 0), (run.Status, LeftBy(run)));
        Assert.Equal((0, 1), (World.Sites[house.Id].Sends, World.Sites[house.Id].Looks));
        Assert.Equal(1, await IstatProofsAsync(host));
        // It was a person who sent it, and the register does not say otherwise.
        Assert.Empty(await SendsAsync(host));
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Site_WithoutASureAnswer_IsNeverTriedAgain(bool breaks)
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite
        {
            OnSend = _ => breaks ? throw new HttpRequestException("The browser is gone.") : Task.FromResult(RegionSite.Answer(IstatSiteResult.Uncertain, PortalReasons.SubmitUncertain)),
        });
        var runId = await StartAsync(host);
        await RunAsync(host, runId);

        var run = await ApproveAsync(host, runId);

        Assert.Equal((AgentRunStatus.Done, 0, 1), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Contains("prima di inviare di nuovo", Assert.Single(await TodosAsync(host), IsAboutIstat).Reason, StringComparison.Ordinal);
        await RunAsync(host, await StartAsync(host));
        Assert.Equal(1, World.Sites[house.Id].Sends);
    }

    [PostgresTheory]
    [InlineData(IstatSiteResult.Refused, PortalReasons.SubmitRejected, "La regione ha rifiutato", "un'altra casa")]
    [InlineData(IstatSiteResult.NotDone, PortalReasons.PageChanged, "Non è partito nulla", "La pagina del sito è cambiata")]
    public async Task Site_ThatSaysNoOrChanged_StopsForEveryHouseAndLeavesThemToAPerson(IstatSiteResult result, string reason, string first, string other)
    {
        var host = await HostAsync();
        var site = () => new RegionSite { OnSend = _ => Task.FromResult(RegionSite.Answer(result, reason)) };
        var tried = await OpenHouseAsync(host, name: "Casa A TEST", site: site());
        var after = await OpenHouseAsync(host, name: "Casa B TEST", site: site());
        var runId = await StartAsync(host);
        await RunAsync(host, runId);

        var run = await ApproveAsync(host, runId);

        Assert.Equal((AgentRunStatus.Done, 0, 2), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Equal((1, 0), (World.Sites[tried.Id].Sends, World.Sites[after.Id].Sends));
        var todos = (await TodosAsync(host)).Where(IsAboutIstat).ToDictionary(todo => todo.EntityId!.Value, todo => todo.Reason!);
        Assert.Contains(first, todos[tried.Id], StringComparison.Ordinal);
        Assert.Contains("Non è partito nulla", todos[after.Id], StringComparison.Ordinal);
        Assert.Contains(other, todos[after.Id], StringComparison.Ordinal);
        Assert.Empty(await DaysAsync(after));
        Assert.Equal(result == IstatSiteResult.Refused ? 31 : 0, (await DaysAsync(tried)).Count);
        Assert.Empty(await SendsAsync(host));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Site_ThatDoesNotAnswer_IsTriedOnceMoreWithTheSameYes(bool comesBack)
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite());
        var site = World.Sites[house.Id];
        site.OnSend = work => Task.FromResult(comesBack && site.Sends > 1
            ? RegionSite.Answer(IstatSiteResult.Sent, PortalReasons.Submitted, RegionSite.ReceiptOf(work))
            : RegionSite.Answer(IstatSiteResult.NotDone, PortalReasons.SiteDown));
        var runId = await StartAsync(host);
        await RunAsync(host, runId);

        var run = await ApproveAsync(host, runId);
        for (var minute = 0; run.Status == AgentRunStatus.Running && minute < 10; minute++)
        {
            World.Clock.Advance(TimeSpan.FromMinutes(2));
            run = await RunAsync(host, runId);
        }

        Assert.Equal((AgentRunStatus.Done, comesBack ? 1 : 0, comesBack ? 0 : 1), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Equal(2, site.Sends);
        Assert.Equal(comesBack ? 1 : 0, await IstatProofsAsync(host));
        if (!comesBack)
            Assert.Contains("Il sito non risponde", Assert.Single(await TodosAsync(host), IsAboutIstat).Reason, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Yes_IsWorthForTheNumbersItWasGivenFor()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite());
        var runId = await StartAsync(host);
        await RunAsync(host, runId);
        await DecemberStayAsync(house, 1, day: 20);

        var asked = await ApproveAsync(host, runId);

        Assert.Equal(AgentRunStatus.WaitingPerson, asked.Status);
        Assert.Equal(("3", "9"), ((await AskedAsync(runId)).Facts["arrivals"], (await AskedAsync(runId)).Facts["nights"]));
        Assert.Equal(0, World.Sites[house.Id].Sends);

        var done = await ApproveAsync(host, runId);
        Assert.Equal((AgentRunStatus.Done, 1), (done.Status, SentBy(done)));
        Assert.Equal(1, World.Sites[house.Id].Sends);
    }

    [PostgresFact]
    public async Task Stays_StillToComplete_AreAskedForBeforeAnything()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite());
        await DecemberStayAsync(house, 2, day: 20, registered: false);

        var run = await RunAsync(host, await StartAsync(host));

        Assert.Equal((AgentRunStatus.Done, 0, 1), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Contains("Da completare: 1.", Assert.Single(await TodosAsync(host), IsAboutIstat).Reason, StringComparison.Ordinal);
        Assert.Equal(0, World.Sites[house.Id].Sends);
    }

    [PostgresFact]
    public async Task Send_TwoAtTheSameTime_OnlyOneReachesTheSite()
    {
        var host = await HostAsync();
        var (inside, goOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        var house = await OpenHouseAsync(host, site: new RegionSite
        {
            OnSend = async work =>
            {
                inside.TrySetResult();
                await goOn.Task;
                return RegionSite.Answer(IstatSiteResult.Sent, PortalReasons.Submitted, RegionSite.ReceiptOf(work));
            },
        });
        var plan = Assert.Single(await PlanAsync(host));

        var first = SendAsync(host, plan);
        await inside.Task;
        var second = await SendAsync(host, plan);
        var meanwhile = Assert.Single(await PlanAsync(host));
        goOn.SetResult();

        Assert.Equal(IstatMonthCodes.Sending, second.Code);
        Assert.Equal((IstatRoute.None, IstatMonthCodes.Sending), (meanwhile.Route, meanwhile.Code));
        Assert.Equal(IstatMonthCodes.Sent, (await first).Code);
        // The same plan once more, as after a call that was lost: the days say that the month left.
        Assert.NotEqual(IstatMonthCodes.Sent, (await SendAsync(host, plan)).Code);
        Assert.Equal(1, World.Sites[house.Id].Sends);
    }

    [PostgresFact]
    public async Task Send_ByTheSiteAndByTheDirectLink_OnlyOneLeaves()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, ComuneTestData.Como, direct: true, site: new RegionSite());
        var direct = Assert.Single(await PlanAsync(host));
        Assert.Equal(IstatRoute.Direct, direct.Route);

        Assert.Equal(IstatMonthCodes.Sent, (await SendAsync(host, direct with { Route = IstatRoute.Site })).Code);
        Assert.NotEqual(IstatMonthCodes.Sent, (await SendAsync(host, direct)).Code);

        Assert.Empty(World.Region.DaysOf(StructureOf(house)));
        Assert.Equal(1, World.Sites[house.Id].Sends);
    }

    [PostgresFact]
    public async Task Site_IsNotForAMonthWithDaysAlreadySentDirectly()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, ComuneTestData.Como, direct: true, site: new RegionSite());
        await Factory.WithDbAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Ross1000Days" ("OrgId","PropertyId","Day","Hash","State","RecordKeys")
            VALUES ({host.OrgId}, {house.Id}, {December}, {"test"}, {"accepted"}, {string.Empty}), ({host.OrgId}, {house.Id}, {December.AddDays(1)}, {"test"}, {"credentials_rejected"}, {string.Empty})
            """));

        var plan = Assert.Single(await PlanAsync(host));

        Assert.Equal((IstatRoute.Person, IstatBlockCodes.DirectCredentialsRefused, IstatBlockCodes.SiteDaysSent), (plan.Route, plan.DirectBlock, plan.SiteBlock));
        Assert.Equal(IstatMonthCodes.Changed, (await SendAsync(host, plan with { Route = IstatRoute.Site })).Code);
        Assert.Equal(0, World.Sites[house.Id].Sends);
    }

    [PostgresFact]
    public async Task SendThatStoppedHalfWay_IsForAPersonToCheck()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite());
        await Factory.WithDbAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Ross1000Days" ("OrgId","PropertyId","Day","Hash","State","RecordKeys","UpdatedAt")
            VALUES ({host.OrgId}, {house.Id}, {December}, {"test"}, {"sending"}, {Ross1000States.SentOnSite}, {ComplianceWorld.Evening.UtcDateTime.AddHours(-3)})
            """));

        var run = await RunAsync(host, await StartAsync(host));

        Assert.Equal((AgentRunStatus.Done, 0, 1), (run.Status, SentBy(run), LeftBy(run)));
        Assert.Equal((0, 1), (World.Sites[house.Id].Sends, World.Sites[house.Id].Looks));
        Assert.Single(await TodosAsync(host), IsAboutIstat);
    }

    [PostgresFact]
    public async Task Check_IsHappyOnlyWhenSomebodyHasWhatIsLeft()
    {
        var host = await HostAsync();
        await OpenHouseAsync(host);

        Assert.False(await CheckAsync(host, IstatMonthAccountedCheck.Name));
        Assert.Null(await CheckAsync(host, IstatMonthAccountedCheck.Name, dryRun: true));
        await RunAsync(host, await StartAsync(host));
        Assert.True(await CheckAsync(host, IstatMonthAccountedCheck.Name));
    }

    [PostgresFact]
    public async Task Flow_CanBeTriedWithoutSendingAnything()
    {
        var host = await HostAsync();
        var house = await OpenHouseAsync(host, site: new RegionSite());
        await OpenHouseAsync(host);
        var flowId = await CreateAsync(host, IstatMonthFlow.Key);

        var trial = await InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentTrialService>().TryAsync(host.OrgId, host.OwnerId, flowId, null, CancellationToken.None));

        Assert.NotEmpty(trial.Cases);
        Assert.All(trial.Cases, tried => Assert.NotEqual(AgentTrialOutcome.Fail, tried.Outcome));
        Assert.Equal((0, 0), (World.Sites[house.Id].Sends, World.Sites[house.Id].Looks));
        Assert.Empty(await DaysAsync(house));
        Assert.DoesNotContain(await TodosAsync(host), IsAboutIstat);
    }

    [PostgresFact]
    public async Task Tool_OfAnotherOrganizationOrOutOfReach_FindsNothingToSend()
    {
        var (host, other) = (await HostAsync(), await HostAsync());
        var house = await OpenHouseAsync(host, site: new RegionSite());
        var plan = Assert.Single(await PlanAsync(host));
        var input = new { month = "2026-12", route = "site", propertyIds = new[] { house.Id }, seal = IstatMonthDesk.SealOf([plan]) };

        var stranger = await CallAsync(other, IstatMonthDesk.SendTool, input);
        var here = await CallAsync(host, IstatMonthDesk.SendTool, input);
        var routes = await DoneAsync(other, IstatMonthDesk.RoutesTool);

        Assert.Equal(AgentStepOutcome.Rejected, stranger.Outcome);
        Assert.Equal(AgentStepOutcome.NeedsConfirmation, here.Outcome);
        Assert.True(routes.GetProperty("nothingToDo").GetBoolean());
        Assert.Equal(0, World.Sites[house.Id].Sends);
    }

    [PostgresFact]
    public async Task Report_HasTheNumbersOfTheHousesOfWhoAsks()
    {
        var (host, other) = (await HostAsync(), await HostAsync());
        await OpenHouseAsync(host, name: "Casa Uno TEST");
        await OpenHouseAsync(other, name: "Casa Altrui TEST");
        using var client = Factory.CreateAuthenticatedClient(host.OwnerId, Owner);

        var csv = await client.GetAsync($"{Report}?from=2026-12&to=2026-12&format=csv");
        var sheet = await client.GetAsync($"{Report}?from=2026-12&to=2026-12&format=xlsx");

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (csv.StatusCode, sheet.StatusCode));
        var lines = Encoding.UTF8.GetString(await csv.Content.ReadAsByteArrayAsync()).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(32, lines.Count(line => line.Contains("Casa Uno TEST", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, line => line.Contains("Casa Altrui TEST", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("TestSurname", StringComparison.Ordinal));
        Assert.StartsWith("PK", Encoding.ASCII.GetString(await sheet.Content.ReadAsByteArrayAsync()), StringComparison.Ordinal);

        foreach (var wrong in new[] { "from=2027-01&to=2027-01", "from=2026-11&to=2026-12", "from=dicembre&to=dicembre", string.Empty })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Report}?{wrong}")).StatusCode);
    }

    [PostgresFact]
    public async Task Report_WithTheEngineOff_DoesNotExist()
    {
        var host = await HostAsync();
        using var client = Factory.CreateAuthenticatedClient(host.OwnerId, Owner);
        var configuration = Factory.Services.GetRequiredService<IConfiguration>();
        configuration[$"Features:{FeatureFlags.AgentEngine}"] = "false";
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Report}?from=2026-12&to=2026-12")).StatusCode);
        }
        finally
        {
            configuration[$"Features:{FeatureFlags.AgentEngine}"] = "true";
        }
    }

    private async Task<House> OpenHouseAsync(Host host, string comune = ComuneTestData.Bologna, bool direct = false, RegionSite? site = null, int guests = 2, string? name = null)
    {
        var house = await HouseAsync(host, account: false, comune: comune, istatProof: false);
        await Factory.WithDbAsync(async db =>
        {
            await db.Properties.IgnoreQueryFilters().Where(p => p.Id == house.Id).ExecuteUpdateAsync(set => set
                .SetProperty(p => p.CinCode, RegionSite.CinOf(house.Id)).SetProperty(p => p.Name, p => name ?? p.Name));
            if (!direct)
                return;
            db.PropertyIstatCredentials.Add(new PropertyIstatCredentials
            {
                OrgId = host.OrgId,
                PropertyId = house.Id,
                Username = "sandbox",
                Password = "fictional",
                StructureCode = StructureOf(house),
            });
            await db.SaveChangesAsync();
            World.Region.Since[house.Id] = December.AddMonths(-6);
        });
        if (site is not null)
            World.Sites[house.Id] = site;
        await DecemberStayAsync(house, guests);
        return house;
    }

    private Task<Booking> DecemberStayAsync(House house, int guests, int day = 10, bool registered = true)
    {
        var arrival = December.AddDays(day - 1);
        return StayAsync(house, ComplianceWorld.Today.DayNumber - arrival.DayNumber, guests, Sent.Not, configure: booking => IstatStays.Complete(booking, arrival, guests, registered));
    }

    private Task<Guid> StartAsync(Host host) => StartAsync(host, IstatMonthFlow.Key);

    private async Task<AgentRun> ApproveAsync(Host host, Guid runId)
    {
        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(host, runId, AgentAnswerOptions.Approve));
        return await RunAsync(host, runId);
    }

    private Task<IReadOnlyList<IstatMonthPlan>> PlanAsync(Host host) =>
        InOrgAsync(host.OrgId, services => services.GetRequiredService<IIstatMonths>().PlanAsync(host.OrgId, December, null, CancellationToken.None));

    private Task<IstatMonthOutcome> SendAsync(Host host, IstatMonthPlan plan) =>
        InOrgAsync(host.OrgId, services => services.GetRequiredService<IIstatMonths>().SendAsync(new IstatMonthWork(host.OrgId, host.OwnerId, null, plan), CancellationToken.None));

    private async Task<List<string>> DaysAsync(House house)
    {
        List<string> states = [];
        await Factory.WithDbAsync(async db => states = await db.Database.SqlQuery<string>($"""SELECT "State" AS "Value" FROM "Ross1000Days" WHERE "PropertyId" = {house.Id}""").ToListAsync());
        return states;
    }

    private async Task<List<ComplianceSendLogEntry>> SendsAsync(Host host)
    {
        List<ComplianceSendLogEntry> sends = [];
        await Factory.WithDbAsync(async db => sends = await db.ComplianceSendLogEntries.IgnoreQueryFilters().AsNoTracking()
            .Where(send => send.OrgId == host.OrgId && send.Kind == ComplianceSendKind.IstatPeriod).ToListAsync());
        return sends;
    }

    private async Task<int> IstatProofsAsync(Host host)
    {
        var count = 0;
        await Factory.WithDbAsync(async db => count = await db.ManualComplianceProofs.IgnoreQueryFilters().CountAsync(p => p.OrgId == host.OrgId && p.Kind == ManualProofKind.IstatProof));
        return count;
    }

    private static bool IsAboutIstat(InternalActivity todo) => todo.ActivityType == nameof(ActivityType.IstatToCheck);

    private static string StructureOf(House house) => $"TEST{house.Id.ToString("N")[..12]}";

    private static int SentBy(AgentRun run) => SendOf(run).GetProperty("sent").GetInt32();

    private static int LeftBy(AgentRun run) => SendOf(run).GetProperty("left").GetInt32();

    private static JsonElement SendOf(AgentRun run) => Output(run, IstatMonthFlow.SendStep);
}
