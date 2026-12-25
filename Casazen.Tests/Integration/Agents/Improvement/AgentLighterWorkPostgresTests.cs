using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Improvement;

/// <summary>What a step always does in the same way passes to the code, and only that.</summary>
public sealed class AgentLighterWorkPostgresTests : ImprovementTestBase, IClassFixture<ImprovementWorld>
{
    private const int TokensPerCase = 45;
    private const string Flag = $"Features:{FeatureFlags.AgentDistillation}";

    public AgentLighterWorkPostgresTests(ImprovementWorld world)
        : base(world) => Factory.Services.GetRequiredService<IConfiguration>()[Flag] = "true";

    private async Task<List<AgentRun>> CasesAsync(Case at, int count, bool sunday = false, int firstWeek = 1, bool sameDay = false)
    {
        var runs = new List<AgentRun>();
        foreach (var stay in await StaysAsync(at, count, sunday, firstWeek))
        {
            runs.Add(await RunCaseAsync(at, stay));
            if (!sameDay)
                Factory.Clock.Advance(TimeSpan.FromDays(1));
        }

        return runs;
    }

    private async Task<Case> LearnedAsync()
    {
        var at = await OpenAsync();
        Assert.All(await CasesAsync(at, 6), run => Assert.Equal(AgentRunStatus.Done, run.Status));
        await NightAsync(at.Workspace.OrgId);
        return at;
    }

    private async Task<Case> AcceptedAsync()
    {
        var at = await LearnedAsync();
        await ReadAsync(await Client(at.Workspace.OwnerId).PostAsync($"{Improvements}/{Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).Id}/accept", null));
        return at;
    }

    private async Task<int> AskedInAsync(Case at, Func<Task> work)
    {
        var before = World.Obedient.AnswersFor(at.Workspace.OrgId);
        await work();
        return World.Obedient.AnswersFor(at.Workspace.OrgId) - before;
    }

    private Task TimeIsUpAsync(Case at) => Factory.WithDbAsync(db =>
        db.AgentCandidates.IgnoreQueryFilters().Where(row => row.OrgId == at.Workspace.OrgId).ExecuteUpdateAsync(set => set.SetProperty(row => row.ObserveUntil, Now.AddMinutes(-1))));

    [PostgresFact]
    public async Task Night_SameWorkInEveryCase_ProposesTheCodeWithoutAskingTheAi()
    {
        var at = await OpenAsync();
        await CasesAsync(at, 6);

        var asked = await AskedInAsync(at, () => NightAsync(at.Workspace.OrgId));

        Assert.Equal((0, 0), (asked, World.Obedient.QuestionsOf(at.Workspace.OrgId)));
        var candidate = Assert.Single(await CandidatesAsync(at.Workspace.OrgId));
        Assert.Equal(AgentCandidateStatus.Proposed, candidate.Status);
        var shown = Assert.Single((await ReadAsync(await Client(at.Workspace.OwnerId).GetAsync(Improvements))).EnumerateArray().ToList());
        var saving = shown.GetProperty("saving");
        Assert.Equal((TokensPerCase, 0, 6, 6), (saving.GetProperty("before").GetInt32(), saving.GetProperty("after").GetInt32(), saving.GetProperty("recognized").GetInt32(), saving.GetProperty("cases").GetInt32()));
        Assert.DoesNotContain("$from", shown.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, (await FlowAsync(at)).ActiveVersion);
    }

    [PostgresFact]
    public async Task Night_FlagOff_ProposesNothing()
    {
        Factory.Services.GetRequiredService<IConfiguration>()[Flag] = "false";
        var at = await LearnedAsync();

        Assert.Empty(await CandidatesAsync(at.Workspace.OrgId));
    }

    [PostgresFact]
    public async Task Run_FlagTurnedOffAfterTheYes_TheAiWorksAgain()
    {
        var at = await AcceptedAsync();
        Factory.Services.GetRequiredService<IConfiguration>()[Flag] = "false";

        Assert.Equal(3, await AskedInAsync(at, () => CasesAsync(at, 1, firstWeek: 10)));
    }

    [PostgresFact]
    public async Task Night_AllInTwoDays_IsTooSoon()
    {
        var at = await OpenAsync();
        await CasesAsync(at, 6, sameDay: true);
        await NightAsync(at.Workspace.OrgId);

        Assert.Empty(await CandidatesAsync(at.Workspace.OrgId));
    }

    [PostgresFact]
    public async Task Night_SupplierChosenByTheDay_StaysWithTheAi()
    {
        var at = await OpenAsync(words: (anna, marco) => $"Trova chi pulisce la casa. La domenica chiedi a Marco ({marco}), gli altri giorni a Anna ({anna}).");
        await CasesAsync(at, 3, sunday: true);
        await CasesAsync(at, 3, firstWeek: 10);
        await NightAsync(at.Workspace.OrgId);

        var saving = AgentImprovementResults.FromStored(Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).ResultsJson).Saving!;
        Assert.Equal((false, TokensPerCase, 30), (saving.Ends, saving.Before, saving.After));
    }

    [PostgresFact]
    public async Task Accept_NextCases_AreDoneWithoutTheAi()
    {
        var at = await AcceptedAsync();

        List<AgentRun> runs = [];
        var asked = await AskedInAsync(at, async () => runs = await CasesAsync(at, 2, firstWeek: 10));

        Assert.Equal(0, asked);
        Assert.All(runs, run => Assert.Equal((AgentRunStatus.Done, 2, 0), (run.Status, run.FlowVersionNumber, run.TokensUsed)));
        foreach (var run in runs)
            Assert.Equal(at.Anna, Assert.Single(await RowsAsync(db => db.ServiceRequests.IgnoreQueryFilters().AsNoTracking().Where(row => row.BookingId == run.BookingId))).SupplierOrgId);
        var stats = (await ReadAsync(await Client(at.Workspace.OwnerId).GetAsync("/api/agents/flows"))).EnumerateArray().Single(flow => flow.GetProperty("id").GetGuid() == at.FlowId).GetProperty("stats");
        Assert.True(stats.GetProperty("tokensPerCase").GetInt32() < TokensPerCase);
        Assert.InRange(stats.GetProperty("tokensThisMonth").GetInt64(), 0, 6 * TokensPerCase);
    }

    [PostgresFact]
    public async Task Accept_CaseThatReadsSomethingNew_IsLeftToTheAi()
    {
        var at = await AcceptedAsync();
        Factory.Probe.Taken[at.Workspace.OrgId] = true;

        Assert.InRange(await AskedInAsync(at, () => CasesAsync(at, 1, firstWeek: 10)), 1, 3);
    }

    [PostgresFact]
    public async Task Accept_AmountOverTheLimitSetLater_StillAsksThePerson()
    {
        var at = await AcceptedAsync();
        await Factory.WithDbAsync(db => db.AgentFlows.IgnoreQueryFilters().Where(row => row.Id == at.FlowId).ExecuteUpdateAsync(set => set.SetProperty(row => row.MaxAmount, 30m)));

        var run = Assert.Single(await CasesAsync(at, 1, firstWeek: 10));

        Assert.Equal(AgentRunStatus.WaitingPerson, run.Status);
        Assert.Empty(await RowsAsync(db => db.ServiceRequests.IgnoreQueryFilters().Where(row => row.BookingId == run.BookingId)));
    }

    [PostgresFact]
    public async Task Dismiss_TheSameWork_IsNotProposedAgain()
    {
        var at = await LearnedAsync();
        var candidate = Assert.Single(await CandidatesAsync(at.Workspace.OrgId));
        Assert.Equal(HttpStatusCode.NoContent, (await Client(at.Workspace.OwnerId).PostAsync($"{Improvements}/{candidate.Id}/dismiss", null)).StatusCode);

        await CasesAsync(at, 2, firstWeek: 10);
        await NightAsync(at.Workspace.OrgId);

        Assert.Equal(AgentCandidateStatus.Rejected, Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).Status);
    }

    [PostgresFact]
    public async Task Observe_CasesTakeFewerTokens_ConfirmsWithTheNumberMeasured()
    {
        var at = await AcceptedAsync();
        await CasesAsync(at, 3, firstWeek: 10);
        await TimeIsUpAsync(at);
        await ObserveAsync(at.Workspace.OrgId);

        var results = AgentImprovementResults.FromStored(Assert.Single(await CandidatesAsync(at.Workspace.OrgId)).ResultsJson);
        Assert.Equal((AgentImprovementEndings.Confirmed, 0), (results.Ending, results.Saving!.Measured));
        Assert.Equal(2, (await FlowAsync(at)).ActiveVersion);
    }

    [PostgresFact]
    public async Task Observe_CasesTakeAsManyTokens_GoesBack()
    {
        var at = await AcceptedAsync();
        Factory.Services.GetRequiredService<IConfiguration>()[Flag] = "false";
        await CasesAsync(at, 3, firstWeek: 10);
        await TimeIsUpAsync(at);
        await ObserveAsync(at.Workspace.OrgId);

        var candidate = Assert.Single(await CandidatesAsync(at.Workspace.OrgId));
        Assert.Equal((AgentCandidateStatus.RolledBack, AgentImprovementEndings.NoSaving), (candidate.Status, AgentImprovementResults.FromStored(candidate.ResultsJson).Ending));
        Assert.Equal(1, (await FlowAsync(at)).ActiveVersion);
    }

    [PostgresFact]
    public async Task Versions_WayWrittenByTheClient_IsDropped()
    {
        var at = await OpenAsync();
        var version = Assert.Single(await RowsAsync(db => db.AgentFlowVersions.IgnoreQueryFilters().AsNoTracking().Where(row => row.FlowId == at.FlowId)));
        var definition = JsonNode.Parse(version.DefinitionJson)!;
        definition["steps"]![0]!["way"] = JsonNode.Parse("""{"fit":"x","ends":true,"moves":[{"tool":"test.order","input":{"who":"chiunque","amount":10},"reads":false,"answers":[]}]}""");

        var response = await Client(at.Workspace.OwnerId).PostAsJsonAsync($"/api/agents/flows/{at.FlowId}/versions", new { definition, baseVersion = 1 });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.All(await RowsAsync(db => db.AgentFlowVersions.IgnoreQueryFilters().AsNoTracking().Where(row => row.FlowId == at.FlowId)), row => Assert.DoesNotContain("chiunque", row.DefinitionJson, StringComparison.Ordinal));
    }
}
