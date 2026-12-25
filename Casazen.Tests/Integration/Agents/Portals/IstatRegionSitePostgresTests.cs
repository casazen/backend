using System.Net;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Agents.Compliance;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>The ISTAT month on the site of a region, with a real browser and a made-up site that counts what it receives.</summary>
public class IstatRegionSitePostgresTests(PortalWorld world) : PortalTestBase(world)
{
    private const string Cin = "IT037006C2TEST0001";

    private const string Flow = $$"""
        {
          "schema": 2,
          "goal": { "text": "L'ISTAT del mese è inviato", "checks": ["istat.month_accounted", "steps.completed"] },
          "steps": [{ "key": "invia", "kind": "builtin", "target": "{{IstatMonthJob.Name}}" }],
          "limits": { "maxSteps": 50, "maxTokens": 0, "currency": "EUR" }
        }
        """;

    [PostgresFact]
    public async Task Month_IsSentOnceProvedByItsReceiptAndFiled()
    {
        var workspace = await RegionHouseAsync();
        await ConnectAsync(workspace, Access());
        var runId = await StartFlowAsync(workspace);

        var asked = await RunAsync(workspace, runId);

        Assert.True(asked.Status == AgentRunStatus.WaitingPerson, $"{asked.Status} {asked.StatusCode}");
        Assert.Equal(IstatMonthCodes.AskSite, (await WaitOfAsync(runId)).Code);
        Assert.Equal(0, Portal.RegionFilingsReceived);

        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var done = await RunAsync(workspace, runId);

        Assert.True(done.Status == AgentRunStatus.Done, $"{done.Status} {done.StatusCode}");
        Assert.Equal(new FakePortal.RegionFiling("2", "2", "6"), Assert.Single(Portal.RegionFilings).Value);
        Assert.Equal((Cin, Month.ToString("MM", System.Globalization.CultureInfo.InvariantCulture)), Assert.Single(Portal.RegionFilings).Key);
        Assert.Equal((workspace.Property.Id, Month), await ProofAsync(workspace));
        Assert.Empty(await LeftAsync(workspace));
        var receipt = (await StepsAsync(runId)).SelectMany(step => step.EvidenceJson is { } said ? Json(said).EnumerateArray().Select(e => e.GetProperty("reference").GetString()!) : [])
            .First(url => url.Contains("/receipts/", StringComparison.Ordinal));
        var file = await Client(workspace.OwnerId).GetAsync(receipt);
        Assert.Equal((HttpStatusCode.OK, "application/pdf"), (file.StatusCode, file.Content.Headers.ContentType!.MediaType));

        var again = await RunAsync(workspace, await StartFlowAsync(workspace));
        Assert.Equal(AgentRunStatus.Done, again.Status);
        Assert.Equal(1, Portal.RegionFilingsReceived);
    }

    [PostgresFact]
    public async Task Month_APersonAlreadySent_IsRecognizedAndNotSentAgain()
    {
        var workspace = await RegionHouseAsync();
        await ConnectAsync(workspace, Access());
        Portal.RegionFilings[(Cin, Month.ToString("MM", System.Globalization.CultureInfo.InvariantCulture))] = new FakePortal.RegionFiling("2", "2", "6");

        var run = await SendAsync(workspace);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal(0, Portal.RegionFilingsReceived);
        Assert.NotNull(await ProofAsync(workspace));
        Assert.Empty(await LeftAsync(workspace));
    }

    [PostgresFact]
    public async Task Receipt_WithOtherNumbers_GoesToAPersonAndTheMonthDoesNotLeaveAgain()
    {
        var workspace = await RegionHouseAsync();
        await ConnectAsync(workspace, Access());
        Portal.RegionReceiptAdds = 1;

        var run = await SendAsync(workspace);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Null(await ProofAsync(workspace));
        Assert.Contains("sono diversi da quelli dei tuoi soggiorni", Assert.Single(await LeftAsync(workspace)), StringComparison.Ordinal);
        await RunAsync(workspace, await StartFlowAsync(workspace));
        Assert.Equal(1, Portal.RegionFilingsReceived);

        // Somebody corrects it on the site: the next look finds the right receipt.
        Portal.RegionReceiptAdds = 0;
        await RunAsync(workspace, await StartFlowAsync(workspace));
        Assert.NotNull(await ProofAsync(workspace));
        Assert.Empty(await LeftAsync(workspace));
        Assert.Equal(1, Portal.RegionFilingsReceived);
    }

    [PostgresTheory]
    [InlineData("refused", 1, "La regione ha rifiutato")]
    [InlineData("lost", 1, "Non sappiamo se la regione ha ricevuto")]
    [InlineData("changed", 0, "Non è partito nulla")]
    public async Task Site_ThatDoesNotTakeIt_LeavesTheMonthToAPersonAndIsNotTriedAgain(string how, int received, string words)
    {
        var workspace = await RegionHouseAsync();
        var id = await ConnectAsync(workspace, Access());
        (Portal.RefusesFilings, Portal.LosesFilings, Portal.RegionFormChanged) = (how == "refused", how == "lost", how == "changed");

        var run = await SendAsync(workspace);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal(received, Portal.RegionFilingsReceived);
        Assert.Null(await ProofAsync(workspace));
        Assert.Contains(words, Assert.Single(await LeftAsync(workspace)), StringComparison.Ordinal);
        Assert.Equal("connected", Text(await GetAsync(workspace, id), "status"));
        await RunAsync(workspace, runId: run.Id);
        Assert.Equal(received, Portal.RegionFilingsReceived);
    }

    [PostgresTheory]
    [InlineData(false, "non è collegato per questa casa")]
    [InlineData(true, "senza permettere a CasaZen di inviare")]
    public async Task Site_NotConnectedOrNotAllowed_IsNotOpenedAndThePersonKnowsWhy(bool connected, string words)
    {
        var workspace = await RegionHouseAsync();
        if (connected)
            await ConnectAsync(workspace, Access(IstatPortalSite.ReceiptOperation));

        var run = await RunAsync(workspace, await StartFlowAsync(workspace));

        Assert.True(run.Status == AgentRunStatus.Done, $"{run.Status} {run.StatusCode}");
        Assert.Contains(words, Assert.Single(await LeftAsync(workspace)), StringComparison.Ordinal);
        Assert.Equal(0, Portal.RegionFilingsReceived);
        Assert.Equal(connected ? 1 : 0, Portal.PasswordsReceived);
    }

    [PostgresFact]
    public async Task Access_ThatExpired_WaitsForThePersonAndGoesOnWithTheSameYes()
    {
        var workspace = await RegionHouseAsync();
        var client = Client(workspace.OwnerId);
        var id = await CreateAsync(workspace, new
        {
            portalKey = FakeRegionCards.Key,
            accessKind = "assisted",
            allowedOperations = new[] { IstatPortalSite.SubmitOperation, IstatPortalSite.ReceiptOperation },
        });
        await SignInByHandAsync(client, id);
        await World.RunJobsAsync();
        var runId = await StartFlowAsync(workspace);
        await RunAsync(workspace, runId);
        Portal.ForgetSessions();

        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var waiting = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.WaitingPerson, waiting.Status);
        Assert.Equal((AgentWaitKind.PersonalAccess, PortalReasons.AccessNeeded), ((await WaitOfAsync(runId)).Kind, (await WaitOfAsync(runId)).Code));
        Assert.Equal(0, Portal.RegionFilingsReceived);

        await SignInByHandAsync(client, id);
        var done = await RunAsync(workspace, runId);

        Assert.True(done.Status == AgentRunStatus.Done, $"{done.Status} {done.StatusCode}");
        Assert.Equal(1, Portal.RegionFilingsReceived);
        Assert.NotNull(await ProofAsync(workspace));
    }

    [PostgresTheory]
    [InlineData("")]
    [InlineData(""", "tools": ["istat.month.send", "istat.month.handover"]""")]
    public async Task Month_SentAndProved_IsNoActionOutsideTheFlow(string tools)
    {
        var workspace = await RegionHouseAsync();
        await ConnectAsync(workspace, Access());
        var flow = Flow.Replace($"\"target\": \"{IstatMonthJob.Name}\"", $"\"target\": \"{IstatMonthJob.Name}\"{tools}", StringComparison.Ordinal);
        // Its receipt has other numbers: a person gets the month, and the next look goes back to the site for the right one.
        Portal.RegionReceiptAdds = 1;
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, flow));
        await RunAsync(workspace, runId);
        Factory.Clock.Advance(TimeSpan.FromSeconds(5));
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        Factory.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
        Portal.RegionReceiptAdds = 0;
        await RunAsync(workspace, await StartAsync(workspace, await ActiveFlowAsync(workspace, flow)));

        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<AgentWriteAudit>().RunAsync(CancellationToken.None);
            return true;
        });

        await Factory.WithDbAsync(async db =>
        {
            var rows = await db.AgentToolExecutions.IgnoreQueryFilters().AsNoTracking().Where(row => row.OrgId == workspace.OrgId).ToListAsync();
            Assert.All([IstatMonthDesk.SendTool, IstatMonthDesk.HandOverTool, IstatMonthDesk.ReceiptTool], tool => Assert.Contains(rows, row => row.Tool == tool));
            Assert.All(rows, row => Assert.True(row is { Violation: null, AuditedAt: not null }, $"{row.Tool} {row.Violation}"));
        });
    }

    [PostgresFact]
    public async Task Yes_ThatArrivesInTheNextMonth_SendsNothingAndLeavesTheMonthToAPerson()
    {
        var workspace = await RegionHouseAsync();
        await ConnectAsync(workspace, Access());
        var runId = await StartFlowAsync(workspace);
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
        var asked = Month;
        Factory.Clock.Advance(new DateTime(Now.Year, Now.Month, 1, 8, 0, 0, DateTimeKind.Utc).AddMonths(1) - Now);

        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var run = await RunAsync(workspace, runId);

        Assert.Equal(0, Portal.RegionFilingsReceived);
        Assert.DoesNotContain(await StepsAsync(runId), step => step.ReasonCode == IstatMonthCodes.Proven);
        var left = Assert.Single(await LeftAsync(workspace));
        Assert.Contains($"ISTAT di {asked.ToString("MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("it-IT"))}: il mese è cambiato prima della conferma", left, StringComparison.Ordinal);
        Assert.True(run.Status == AgentRunStatus.Done, $"{run.Status} {run.StatusCode}");
        Assert.Null(await ProofAsync(workspace));
    }

    private DateOnly Month => new DateOnly(Now.Year, Now.Month, 1).AddMonths(-1);

    private static object Access(params string[] operations) => new
    {
        portalKey = FakeRegionCards.Key,
        label = "Regione della prova",
        accessKind = "password",
        username = FakePortal.User,
        password = FakePortal.Password,
        allowedOperations = operations.Length > 0 ? operations : [IstatPortalSite.SubmitOperation, IstatPortalSite.ReceiptOperation],
    };

    /// <summary>A house of the region with two guests for three nights in the month that is over.</summary>
    private async Task<Workspace> RegionHouseAsync()
    {
        var workspace = await SeedAsync();
        await Factory.WithDbAsync(async db =>
        {
            if (!await db.Comuni.AnyAsync())
                await ComuneTestData.ImportSampleAsync(db);
            await db.Properties.IgnoreQueryFilters().Where(p => p.Id == workspace.Property.Id).ExecuteUpdateAsync(set => set
                .SetProperty(p => p.ComuneIstatCode, ComuneTestData.Bologna).SetProperty(p => p.RegionCode, "EMR").SetProperty(p => p.CinCode, Cin));
        });
        Portal.Houses.Add((workspace.Property.Name, Cin));
        var arrival = Month.AddDays(9);
        await Factory.SeedBookingAsync(workspace.Property, arrival.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), booking => IstatStays.Complete(booking, arrival, 2));
        return workspace;
    }

    private async Task<Guid> StartFlowAsync(Workspace workspace) => await StartAsync(workspace, await ActiveFlowAsync(workspace, Flow));

    private async Task<AgentRun> SendAsync(Workspace workspace)
    {
        var runId = await StartFlowAsync(workspace);
        await RunAsync(workspace, runId);
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        return await RunAsync(workspace, runId);
    }

    private async Task<(Guid House, DateOnly Month)?> ProofAsync(Workspace workspace)
    {
        ManualComplianceProof? proof = null;
        await Factory.WithDbAsync(async db => proof = await db.ManualComplianceProofs.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(p => p.OrgId == workspace.OrgId && p.Kind == ManualProofKind.IstatProof));
        return proof is null ? null : (proof.PropertyId, proof.Day);
    }

    private async Task<List<string>> LeftAsync(Workspace workspace)
    {
        List<string> reasons = [];
        await Factory.WithDbAsync(async db => reasons = await db.InternalActivities.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.OrgId == workspace.OrgId && a.CompletedAt == null && a.ActivityType == nameof(ActivityType.IstatToCheck)).Select(a => a.Reason!).ToListAsync());
        return reasons;
    }
}
