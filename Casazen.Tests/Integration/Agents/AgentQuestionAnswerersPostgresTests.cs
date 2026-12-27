using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>A question is offered to whoever may answer it: the pages and the answer go by the same rule.</summary>
public class AgentQuestionAnswerersPostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    [PostgresFact]
    public async Task Question_OfAToolTheMemberMayNotUse_IsNotTheirsToAnswer()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 90 });
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
        using var accountant = Factory.CreateAuthenticatedClient(await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Accountant, ["short-rent"]));
        using var manager = Factory.CreateAuthenticatedClient(await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]));

        var (offeredToTheAccountant, offeredToTheManager) = (await CanAnswerAsync(accountant, runId), await CanAnswerAsync(manager, runId));
        Assert.Equal([false, false, false], offeredToTheAccountant);
        Assert.Equal([true, true, true], offeredToTheManager);

        var waitId = (await ReadAsync(await manager.GetAsync($"/api/agents/runs/{runId}"))).GetProperty("question").GetProperty("id").GetGuid();
        var answer = new { waitId, option = AgentAnswerOptions.Reject };
        await OrgTeamHttp.AssertProblemAsync(await accountant.PostAsJsonAsync($"/api/agents/runs/{runId}/answer", answer), HttpStatusCode.Forbidden, "agent_answer_not_allowed");
        await ReadAsync(await manager.PostAsJsonAsync($"/api/agents/runs/{runId}/answer", answer));
    }

    [PostgresFact]
    public async Task Question_OfTheFlowItself_IsForWhoeverMayAnswerTheFlows()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
        using var accountant = Factory.CreateAuthenticatedClient(await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Accountant, ["short-rent"]));

        var offered = await CanAnswerAsync(accountant, runId);

        Assert.Equal([true, true, true], offered);
    }

    // The three places a question is read from: what there is to answer, the list of the runs, the run.
    private static async Task<bool[]> CanAnswerAsync(HttpClient client, Guid runId)
    {
        var overview = (await ReadAsync(await client.GetAsync("/api/agents/overview"))).GetProperty("questions").EnumerateArray().Single(run => run.GetProperty("id").GetGuid() == runId);
        var listed = (await ReadAsync(await client.GetAsync("/api/agents/runs"))).EnumerateArray().Single(run => run.GetProperty("id").GetGuid() == runId);
        var opened = await ReadAsync(await client.GetAsync($"/api/agents/runs/{runId}"));
        return [.. new[] { overview, listed, opened }.Select(run => run.GetProperty("question").GetProperty("canAnswer").GetBoolean())];
    }
}
