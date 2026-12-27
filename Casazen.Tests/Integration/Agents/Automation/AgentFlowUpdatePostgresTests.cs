using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Automation;

/// <summary>Each test writes a flow, releases a new version of a function and looks at the flow: what the owner did not choose never changes behind them.</summary>
[Collection(AutomationCollection.Name)]
public class AgentFlowUpdatePostgresTests : AutomationTestBase
{
    private const string OneScript = """
        {
          "schema": 2,
          "goal": { "text": "Il lavoro è fatto" },
          "steps": [{ "key": "conti", "kind": "script", "script": "conti", "name": { "it": "Prenota", "en": "Book" } }],
          "limits": { "maxSteps": 12, "maxTokens": 0, "maxAmount": 60, "currency": "EUR" }
        }
        """;

    private const string AskThenScript = """
        {
          "schema": 2,
          "goal": { "text": "Il lavoro è fatto" },
          "steps": [
            { "key": "domanda", "kind": "confirm", "message": "Procedo?" },
            { "key": "conti", "kind": "script", "script": "conti", "after": ["domanda"] }
          ],
          "limits": { "maxSteps": 12, "maxTokens": 0, "maxAmount": 60, "currency": "EUR" }
        }
        """;

    private const string OldBooking = "casazen.test.book({ who: 'Bianchi', amount: 20 }); return { prenotato: true };";
    private const string NewBooking = "casazen.test.book({ supplier: 'Bianchi', amount: 20 }); return { prenotato: true };";

    public AgentFlowUpdatePostgresTests(AutomationWorld world)
        : base(world)
    {
        _ = world.Services;
        world.Shelf.GoBack();
    }

    [PostgresFact]
    public async Task Release_ThatOnlyAdds_IsTriedTurnedOnAndToldWithWhatIsNew()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.note({ text: 'Tutto pronto' });", NoteV2.Name);
        World.Shelf.Release(NoteV2.Name, 2);

        Assert.Equal(AgentFlowUpdateResult.Applied, await UpdateAsync(workspace, flowId));

        var flow = await FlowOfAsync(flowId);
        Assert.Equal((2, 2, AgentFlowStatus.Active), (flow.ActiveVersion, flow.LastVersion, flow.Status));
        Assert.Equal([1, 2], await VersionsUsedAsync(flowId, NoteV2.Name));
        Assert.DoesNotContain(World.Adapting.Requests, request => request.OrgId == workspace.OrgId);
        Assert.DoesNotContain(World.Shelf.Calls, call => call.OrgId == workspace.OrgId);

        var notice = Assert.Single((await ReadAsync(await Client(workspace.OwnerId).GetAsync("/api/agents/notices"))).EnumerateArray());
        Assert.Equal(("applied", 1, 2), (notice.GetProperty("status").GetString(), notice.GetProperty("fromVersion").GetInt32(), notice.GetProperty("toVersion").GetInt32()));
        Assert.Equal("CasaZen ha cambiato «Scrivi una nota». Ho adattato il flusso e l'ho provato su un caso.", notice.GetProperty("text").GetString());
        var item = Assert.Single(notice.GetProperty("items").EnumerateArray());
        Assert.Equal("Adesso puoi scegliere il colore della nota.", item.GetProperty("title").GetString());
        Assert.Contains((workspace.OwnerId, notice.GetProperty("id").GetGuid()), World.Notices.Sent);

        Assert.Equal(AgentFlowUpdateResult.UpToDate, await UpdateAsync(workspace, flowId));
    }

    [PostgresFact]
    public async Task Release_ThatRenamesAFunction_FollowsTheRegisteredTransformationWithoutTheAi()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.letter({ text: 'casazen.test.letter' });", LetterTool.Name);
        World.Shelf.Release(MessageTool.Name, 1);

        Assert.Equal(AgentFlowUpdateResult.Applied, await UpdateAsync(workspace, flowId));

        var script = await ScriptOfAsync(flowId, 2);
        Assert.Equal("return casazen.test.message({ text: 'casazen.test.letter' });", script.Code);
        Assert.Equal([MessageTool.Name], script.AllowedFunctions);
        Assert.DoesNotContain(World.Adapting.Requests, request => request.OrgId == workspace.OrgId);

        var run = await RunAsync(workspace, await StartAsync(workspace, flowId));
        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal([MessageTool.Name], World.Shelf.Calls.Where(call => call.OrgId == workspace.OrgId).Select(call => call.Tool));
    }

    [PostgresFact]
    public async Task Release_ThatChangesTheInput_IsAdaptedByTheAiAndComparedBeforeItIsTurnedOn()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillWrite(workspace.OrgId, NewBooking);

        Assert.Equal(AgentFlowUpdateResult.Applied, await UpdateAsync(workspace, flowId));

        Assert.Equal(NewBooking, (await ScriptOfAsync(flowId, 2)).Code);
        Assert.Equal(OldBooking, (await ScriptOfAsync(flowId, 1)).Code);
        Assert.Equal(AgentVersionAuthor.Builder, (await VersionOfAsync(flowId, 2)).Author);
        await RunAsync(workspace, await StartAsync(workspace, flowId));
        var call = Assert.Single(World.Shelf.Calls, call => call.OrgId == workspace.OrgId);
        Assert.Equal((2, "Bianchi", 20m), (call.Version, call.Input.GetProperty("supplier").GetString(), call.Input.GetProperty("amount").GetDecimal()));
    }

    [PostgresTheory]
    [InlineData("casazen.test.book({ supplier: 'Bianchi', amount: 25 }); return { prenotato: true };")]
    [InlineData("casazen.test.book({ supplier: 'Verdi', amount: 20 }); return { prenotato: true };")]
    [InlineData("casazen.test.book({ supplier: 'Bianchi', amount: 20 + 20 }); return { prenotato: true };")]
    [InlineData("return { prenotato: true };")]
    [InlineData("casazen.test.book({ supplier: 'Bianchi', amount: 20 }); casazen.test.book({ supplier: 'Bianchi', amount: 20 }); return { prenotato: true };")]
    [InlineData("casazen.test.book({ supplier: 'Bianchi', amount: 20 }); return { prenotato: 20 };")]
    public async Task Adaptation_ThatDoesSomethingElse_IsThrownAwayAndTheFlowGoesOnAsBefore(string code)
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillWrite(workspace.OrgId, code);
        World.Adapting.WillWrite(workspace.OrgId, code);

        Assert.Equal(AgentFlowUpdateResult.Kept, await UpdateAsync(workspace, flowId));

        var flow = await FlowOfAsync(flowId);
        Assert.Equal((1, 1, AgentFlowStatus.Active), (flow.ActiveVersion, flow.LastVersion, flow.Status));
        Assert.Equal(AgentFlowNoticeStatus.Kept, Assert.Single(await NoticesOfAsync(flowId)).Status);
        await RunAsync(workspace, await StartAsync(workspace, flowId));
        Assert.Equal(1, Assert.Single(World.Shelf.Calls, call => call.OrgId == workspace.OrgId).Version);
    }

    [PostgresFact]
    public async Task Adaptation_WithNoStayToTryItOn_IsNotTurnedOn()
    {
        var workspace = await base.SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillWrite(workspace.OrgId, NewBooking);

        Assert.Equal(AgentFlowUpdateResult.Kept, await UpdateAsync(workspace, flowId));

        Assert.Equal((1, AgentFlowStatus.Active), await StateAsync(flowId));
    }

    [PostgresFact]
    public async Task Adaptation_ThatIsNotCertain_IsAskedOnce()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillNotBeSure(workspace.OrgId);

        Assert.Equal(AgentFlowUpdateResult.Kept, await UpdateAsync(workspace, flowId));
        Assert.Equal(AgentFlowUpdateResult.UpToDate, await UpdateAsync(workspace, flowId));

        Assert.Single(World.Adapting.Requests, request => request.OrgId == workspace.OrgId);
        Assert.Single(await NoticesOfAsync(flowId));
    }

    [PostgresFact]
    public async Task FunctionThatIsGone_WithNoWayToAdapt_StopsTheFlowAndSaysSo()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Shelf.TakeAway(BookV2.Name, 1);

        Assert.Equal(AgentFlowUpdateResult.Later, await UpdateAsync(workspace, flowId));
        Factory.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(AgentFlowUpdateResult.Kept, await UpdateAsync(workspace, flowId));

        var flow = await FlowOfAsync(flowId);
        Assert.Equal((1, AgentFlowStatus.NeedsAttention, AgentFlowUpdateReasons.NotCertain), (flow.ActiveVersion, flow.Status, flow.AttentionCode));
        Assert.Equal(AgentFlowNoticeStatus.Stopped, Assert.Single(await NoticesOfAsync(flowId)).Status);
    }

    [PostgresFact]
    public async Task Release_ThatLetsAFunctionDoMore_WaitsForTheYesOfTheOwner()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.power({});", PowerV2.Name);
        World.Shelf.Release(PowerV2.Name, 2);

        Assert.Equal(AgentFlowUpdateResult.Offered, await UpdateAsync(workspace, flowId));

        var flow = await FlowOfAsync(flowId);
        Assert.Equal((1, 2, AgentFlowStatus.Active), (flow.ActiveVersion, flow.LastVersion, flow.Status));
        var client = Client(workspace.OwnerId);
        Assert.Equal("available", Assert.Single((await ReadAsync(await client.GetAsync("/api/agents/notices"))).EnumerateArray()).GetProperty("status").GetString());

        await ReadAsync(await RestoreAsync(workspace, flowId, 2));

        Assert.Equal(2, (await FlowOfAsync(flowId)).ActiveVersion);
        Assert.Empty((await ReadAsync(await client.GetAsync("/api/agents/notices"))).EnumerateArray());
        Assert.Equal(AgentFlowUpdateResult.UpToDate, await UpdateAsync(workspace, flowId));
    }

    [PostgresFact]
    public async Task CreditFinished_LetsTheFlowGoOnAndTriesAgainLater()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillEnd(workspace.OrgId, AgentModelReplyKind.OutOfCredit);
        World.Adapting.WillWrite(workspace.OrgId, NewBooking);

        Assert.Equal(AgentFlowUpdateResult.WaitingCredit, await UpdateAsync(workspace, flowId));
        Assert.Equal((1, AgentFlowStatus.Active), await StateAsync(flowId));
        Assert.Empty(await NoticesOfAsync(flowId));

        Assert.Equal(AgentFlowUpdateResult.Applied, await UpdateAsync(workspace, flowId));
        Assert.Equal((2, AgentFlowStatus.Active), await StateAsync(flowId));
    }

    [PostgresFact]
    public async Task CreditFinished_WhenTheOldFunctionIsGone_StopsTheFlowUntilTheCreditIsBackAndTheOwnerSaysYes()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneAgent.Replace("\"test.look\", \"test.order\", \"test.flaky\"", $"\"{NoteV2.Name}\"", StringComparison.Ordinal));
        World.Shelf.Release(NoteV2.Name, 2);
        World.Shelf.TakeAway(NoteV2.Name, 1);
        Factory.Clock.Advance(TimeSpan.FromHours(2));
        World.Adapting.WillEnd(workspace.OrgId, AgentModelReplyKind.OutOfCredit);
        World.Adapting.WillEnd(workspace.OrgId, AgentModelReplyKind.OutOfCredit);

        Assert.Equal(AgentFlowUpdateResult.WaitingCredit, await UpdateAsync(workspace, flowId));
        Assert.Equal(AgentFlowUpdateResult.WaitingCredit, await UpdateAsync(workspace, flowId));

        Assert.Equal((1, AgentFlowStatus.NeedsAttention), await StateAsync(flowId));
        Assert.Equal(AgentFlowNoticeStatus.WaitingCredit, Assert.Single(await NoticesOfAsync(flowId)).Status);

        World.Adapting.WillFinish(workspace.OrgId);
        Assert.Equal(AgentFlowUpdateResult.Offered, await UpdateAsync(workspace, flowId));
        Assert.Equal((1, AgentFlowStatus.NeedsAttention), await StateAsync(flowId));
        var notices = await NoticesOfAsync(flowId);
        Assert.Equal([AgentFlowNoticeStatus.WaitingCredit, AgentFlowNoticeStatus.Available], notices.Select(notice => notice.Status));
        Assert.Equal([true, false], notices.Select(notice => notice.SeenAt is not null));

        await ReadAsync(await RestoreAsync(workspace, flowId, 2));
        Assert.Equal((2, AgentFlowStatus.Active), await StateAsync(flowId));
    }

    [PostgresFact]
    public async Task ChangeOfThePerson_DuringTheUpdate_IsNeverOverwritten()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillWrite(workspace.OrgId, NewBooking, meanwhile: () => EditAsync(workspace, flowId, 1, "Un altro obiettivo"));

        Assert.Equal(AgentFlowUpdateResult.Later, await UpdateAsync(workspace, flowId));

        Assert.Equal((2, AgentFlowStatus.Active), await StateAsync(flowId));
        var version = await VersionOfAsync(flowId, 2);
        Assert.Equal((AgentVersionAuthor.Person, "Un altro obiettivo"), (version.Author, version.Goal));
        Assert.Equal([1, 1], await VersionsUsedAsync(flowId, BookV2.Name));
        Assert.Empty(await NoticesOfAsync(flowId));
    }

    [PostgresFact]
    public async Task VersionTheOwnerWentBackTo_IsNotUpdatedAgain()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.note({ text: 'Tutto pronto' });", NoteV2.Name);
        World.Shelf.Release(NoteV2.Name, 2);
        await UpdateAsync(workspace, flowId);

        await ReadAsync(await RestoreAsync(workspace, flowId, 1));

        Assert.Equal(AgentFlowUpdateResult.UpToDate, await UpdateAsync(workspace, flowId));
        Assert.Equal((1, AgentFlowStatus.Active), await StateAsync(flowId));
    }

    [PostgresFact]
    public async Task VersionWithAFunctionThatIsGone_CannotComeBack()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.note({ text: 'Tutto pronto' });", NoteV2.Name);
        World.Shelf.Release(NoteV2.Name, 2);
        await UpdateAsync(workspace, flowId);
        World.Shelf.TakeAway(NoteV2.Name, 1);
        var client = Client(workspace.OwnerId);

        var refused = await ReadAsync(await RestoreAsync(workspace, flowId, 1), HttpStatusCode.Conflict);

        Assert.Equal("agent_flow_version_outdated", refused.GetProperty("code").GetString());
        Assert.Equal(2, (await FlowOfAsync(flowId)).ActiveVersion);
        var versions = (await ReadAsync(await client.GetAsync($"/api/agents/flows/{flowId}"))).GetProperty("versions").EnumerateArray().ToList();
        Assert.False(versions.Single(version => version.GetProperty("number").GetInt32() == 1).GetProperty("canRestore").GetBoolean());
        Assert.Equal("Adattato alle funzioni nuove di CasaZen", versions.Single(version => version.GetProperty("number").GetInt32() == 2).GetProperty("reason").GetString());
    }

    [PostgresFact]
    public async Task RunAlreadyOpen_EndsWithTheVersionItStartedWith()
    {
        var workspace = await SeedAsync();
        var flowId = await ScriptedFlowAsync(workspace, AskThenScript, AgentAutonomy.WithinLimits, Script(OldBooking, BookV2.Name));
        var runId = await StartAsync(workspace, flowId);
        await RunAsync(workspace, runId);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillWrite(workspace.OrgId, NewBooking);
        Assert.Equal(AgentFlowUpdateResult.Applied, await UpdateAsync(workspace, flowId));

        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var run = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal(1, Assert.Single(World.Shelf.Calls, call => call.OrgId == workspace.OrgId).Version);
    }

    [PostgresFact]
    public async Task Sweep_FindsWhatIsBehindAndQueuesOneJobForEach()
    {
        var workspace = await SeedAsync();
        var behind = await FlowAsync(workspace, "return casazen.test.note({ text: 'Tutto pronto' });", NoteV2.Name);
        var fine = await FlowAsync(workspace, "return casazen.test.power({});", PowerV2.Name);
        World.Shelf.Release(NoteV2.Name, 2);

        await SweepUpdatesAsync();

        var jobs = World.JobsOf<AgentFlowUpdateJob>();
        var job = Assert.Single(jobs, job => job.Args.Contains(behind));
        Assert.DoesNotContain(jobs, queued => queued.Args.Contains(fine));
        await World.RunAsync(job);
        Assert.Equal((2, AgentFlowStatus.Active), await StateAsync(behind));
    }

    // A trial costs, and nobody uses a flow that is stopped: it waits, unless the function it was written with is gone.
    [PostgresFact]
    public async Task Sweep_LeavesAStoppedFlowAloneUntilItGoesOn()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.note({ text: 'Tutto pronto' });", NoteV2.Name);
        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().PauseAsync(workspace.OrgId, workspace.OwnerId, flowId, CancellationToken.None));
        World.Shelf.Release(NoteV2.Name, 2);

        await SweepUpdatesAsync();
        Assert.DoesNotContain(World.JobsOf<AgentFlowUpdateJob>(), job => job.Args.Contains(flowId));

        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().ActivateAsync(workspace.OrgId, workspace.OwnerId, flowId, CancellationToken.None));
        await SweepUpdatesAsync();
        Assert.Contains(World.JobsOf<AgentFlowUpdateJob>(), job => job.Args.Contains(flowId));
    }

    [PostgresFact]
    public async Task TokensOfTheseDaysOver_TheUpdateWaitsForADayToPass()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, OldBooking, BookV2.Name);
        World.Shelf.Release(BookV2.Name, 2);
        World.Adapting.WillWrite(workspace.OrgId, NewBooking);
        // On the ledger of the tokens, which is kept also where nobody observes the calls: all of it on the oldest day that still counts.
        var limits = new AgentImprovementOptions();
        await Factory.WithDbAsync(async db =>
        {
            db.AgentTokenUsages.Add(new AgentTokenUsage
            {
                OrgId = workspace.OrgId,
                Period = Casazen.Core.Utilities.RomeCalendar.TodayInRomeAsDateOnly(Factory.Clock).AddDays(1 - limits.BudgetDays),
                Purpose = AgentTokenPurposes.Updates,
                Tokens = (long)limits.MaxTokensPerDay * limits.BudgetDays,
            });
            await db.SaveChangesAsync();
        });

        Assert.Equal(AgentFlowUpdateResult.Later, await UpdateAsync(workspace, flowId));
        Assert.DoesNotContain(World.Adapting.Requests, request => request.OrgId == workspace.OrgId);

        Factory.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(AgentFlowUpdateResult.Applied, await UpdateAsync(workspace, flowId));
    }

    [PostgresFact]
    public async Task FlagOff_ChangesNothing()
    {
        var workspace = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.note({ text: 'Tutto pronto' });", NoteV2.Name);
        World.Shelf.Release(NoteV2.Name, 2);

        await World.WithoutAsync(FeatureFlags.AgentFlowUpdates, async () =>
        {
            Assert.Equal(AgentFlowUpdateResult.NotAvailable, await UpdateAsync(workspace, flowId));
            await SweepUpdatesAsync();
        });

        Assert.Equal((1, AgentFlowStatus.Active), await StateAsync(flowId));
        Assert.DoesNotContain(World.JobsOf<AgentFlowUpdateJob>(), job => job.Args.Contains(flowId));
    }

    [PostgresFact]
    public async Task Notices_AreOfOnePersonInOneOrganization()
    {
        var workspace = await SeedAsync();
        var stranger = await SeedAsync();
        var flowId = await FlowAsync(workspace, "return casazen.test.note({ text: 'Tutto pronto' });", NoteV2.Name);
        World.Shelf.Release(NoteV2.Name, 2);
        await UpdateAsync(workspace, flowId);
        var id = Assert.Single(await NoticesOfAsync(flowId)).Id;
        var client = Client(workspace.OwnerId);

        Assert.Empty((await ReadAsync(await Client(stranger.OwnerId).GetAsync("/api/agents/notices"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await Client(stranger.OwnerId).PostAsync($"/api/agents/notices/{id}/seen", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Factory.CreateClient().GetAsync("/api/agents/notices")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/agents/notices/{id}/seen", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/agents/notices/{id}/seen", null)).StatusCode);
        Assert.Empty((await ReadAsync(await client.GetAsync("/api/agents/notices"))).EnumerateArray());

        await World.WithoutAsync(FeatureFlags.AgentEngine, async () =>
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/notices")).StatusCode));
    }

    // A trial needs a stay that is over: without one, code written again proves nothing.
    private new async Task<Workspace> SeedAsync()
    {
        var workspace = await base.SeedAsync();
        await Factory.SeedBookingAsync(workspace.Property, Now.AddDays(-5));
        return workspace;
    }

    private static AgentScriptDraft Script(string code, string function) => new("conti", code, "Fa il lavoro.", [function]);

    private Task<Guid> FlowAsync(Workspace workspace, string code, string function) => ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(code, function));

    private Task<AgentFlowUpdateResult> UpdateAsync(Workspace workspace, Guid flowId) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowUpdater>().UpdateAsync(workspace.OrgId, flowId, CancellationToken.None));

    private Task<HttpResponseMessage> RestoreAsync(Workspace workspace, Guid flowId, int version) =>
        Client(workspace.OwnerId).PostAsJsonAsync($"/api/agents/flows/{flowId}/restore", new { version });

    private async Task SweepUpdatesAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentFlowUpdateJob>().ExecuteAsync(CancellationToken.None);
    }

    private Task EditAsync(Workspace workspace, Guid flowId, int version, string goal) => InOrgAsync(workspace.OrgId, services =>
    {
        var definition = AgentFlowDefinition.Parse(Json(OneScript.Replace("Il lavoro è fatto", goal, StringComparison.Ordinal)));
        return services.GetRequiredService<IAgentFlowService>().AddVersionAsync(
            workspace.OrgId, workspace.OwnerId, flowId, new AgentVersionDraft(definition, "Cambio io", version, AgentVersionAuthor.Person, null), CancellationToken.None);
    });

    private async Task<(int ActiveVersion, AgentFlowStatus Status)> StateAsync(Guid flowId) => await FlowOfAsync(flowId) is var flow ? (flow.ActiveVersion, flow.Status) : default;

    private Task<AgentFlow> FlowOfAsync(Guid flowId) => ReadDbAsync(db => db.AgentFlows.IgnoreQueryFilters().AsNoTracking().SingleAsync(flow => flow.Id == flowId));

    private Task<AgentFlowVersion> VersionOfAsync(Guid flowId, int number) =>
        ReadDbAsync(db => db.AgentFlowVersions.IgnoreQueryFilters().AsNoTracking().SingleAsync(version => version.FlowId == flowId && version.Number == number));

    private async Task<AgentScript> ScriptOfAsync(Guid flowId, int number)
    {
        var version = await VersionOfAsync(flowId, number);
        return await ReadDbAsync(db => db.AgentScripts.IgnoreQueryFilters().AsNoTracking().SingleAsync(script => script.FlowVersionId == version.Id));
    }

    private Task<List<AgentFlowNotice>> NoticesOfAsync(Guid flowId) =>
        ReadDbAsync(db => db.AgentFlowNotices.IgnoreQueryFilters().AsNoTracking().Where(notice => notice.FlowId == flowId).OrderBy(notice => notice.CreatedAt).ToListAsync());

    private Task<List<int>> VersionsUsedAsync(Guid flowId, string function) => ReadDbAsync(db =>
        db.AgentFlowDependencies.IgnoreQueryFilters().AsNoTracking().Where(row => row.FlowId == flowId && row.FunctionName == function)
            .Join(db.AgentFlowVersions.IgnoreQueryFilters(), row => row.FlowVersionId, version => version.Id, (row, version) => new { version.Number, row.FunctionVersion })
            .OrderBy(row => row.Number).Select(row => row.FunctionVersion).ToListAsync());

    private async Task<T> ReadDbAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        T found = default!;
        await Factory.WithDbAsync(async db => found = await read(db));
        return found;
    }
}
