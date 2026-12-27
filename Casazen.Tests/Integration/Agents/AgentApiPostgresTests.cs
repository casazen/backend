using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentApiPostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    private const string Manager = "PropertyOwner,PropertyManager";

    private HttpClient Client(string userId) => Factory.CreateAuthenticatedClient(userId, Manager);

    private Task NameAsync(string userId, string firstName, string lastName) => Factory.WithDbAsync(db => db.Users.Where(user => user.Id == userId)
        .ExecuteUpdateAsync(set => set.SetProperty(user => user.FirstName, firstName).SetProperty(user => user.LastName, lastName)));

    private async Task<List<(string? Name, bool IsMe)?>> AssigneesAsync(string userId, Guid runId)
    {
        var client = Client(userId);
        var listed = (await ReadAsync(await client.GetAsync("/api/agents/runs"))).EnumerateArray().Single(run => run.GetProperty("id").GetGuid() == runId);
        return [AssigneeOf(listed), AssigneeOf(await ReadAsync(await client.GetAsync($"/api/agents/runs/{runId}")))];
    }

    private static (string? Name, bool IsMe)? AssigneeOf(JsonElement run) =>
        run.GetProperty("assignee") is { ValueKind: JsonValueKind.Object } person ? (person.GetProperty("name").GetString(), person.GetProperty("isMe").GetBoolean()) : null;

    private static object NewFlow(string definition, string? name = null, object? propertyIds = null) =>
        new { name = name ?? $"Pulizie {Guid.NewGuid():N}", goal = "La casa è pronta", definition = Json(definition), autonomy = "withinLimits", propertyIds };

    private static async Task<JsonElement> CreateAsync(HttpClient client, string definition = OneAgent, string? name = null, object? propertyIds = null) =>
        await ReadAsync(await client.PostAsJsonAsync("/api/agents/flows", NewFlow(definition, name, propertyIds)), HttpStatusCode.Created);

    private static string PathOf(JsonElement flow) => $"/api/agents/flows/{flow.GetProperty("id").GetGuid()}";

    [PostgresFact]
    public async Task Flow_FromCreationToDelete_HasTheShapeOfTheContract()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);

        var created = await CreateAsync(client);

        Assert.Equal("draft", created.GetProperty("status").GetString());
        Assert.Equal("withinLimits", created.GetProperty("autonomy").GetString());
        Assert.Equal("La casa è pronta", created.GetProperty("goal").GetString());
        Assert.Equal(1, created.GetProperty("version").GetInt32());
        Assert.True(created.GetProperty("canEdit").GetBoolean());
        Assert.True(created.GetProperty("usesAi").GetBoolean());
        Assert.Equal(workspace.OwnerId, created.GetProperty("owner").GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("propertyIds").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("routine").ValueKind);
        Assert.Equal(2, created.GetProperty("definition").GetProperty("schema").GetInt32());
        Assert.Equal(60, created.GetProperty("limits").GetProperty("maxAmount").GetDecimal());
        Assert.False(string.IsNullOrWhiteSpace(created.GetProperty("trigger").GetProperty("label").GetString()));
        var step = Assert.Single(created.GetProperty("steps").EnumerateArray());
        Assert.Equal(("lavoro", "agent", "Pulizie"), (step.GetProperty("key").GetString(), step.GetProperty("kind").GetString(), step.GetProperty("agentName").GetString()));
        Assert.False(created.TryGetProperty("summary", out _));

        var active = await ReadAsync(await client.PostAsync($"{PathOf(created)}/activate", null));
        Assert.Equal("active", active.GetProperty("status").GetString());
        var list = await ReadAsync(await client.GetAsync("/api/agents/flows?status=active&kind=agent&q=pulizie"));
        Assert.Single(list.EnumerateArray());
        Assert.Empty((await ReadAsync(await client.GetAsync("/api/agents/flows?status=paused"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/agents/flows?status=boh")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(PathOf(created))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(PathOf(created))).StatusCode);
    }

    [PostgresFact]
    public async Task Definition_ReadAndSentBack_IsAccepted()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var created = await CreateAsync(client);

        var saved = await ReadAsync(await client.PostAsJsonAsync($"{PathOf(created)}/versions", new { definition = created.GetProperty("definition"), reason = "Uguale", baseVersion = 1 }));

        Assert.Equal(2, saved.GetProperty("version").GetInt32());
        Assert.Equal(created.GetProperty("definition").GetRawText(), saved.GetProperty("definition").GetRawText());
    }

    [PostgresFact]
    public async Task Version_OnAnOldBase_IsRefusedAndRestoreBringsTheOldOneBack()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var created = await CreateAsync(client);
        var changed = Json(OneAgent.Replace("\"maxAmount\": 60", "\"maxAmount\": 80", StringComparison.Ordinal));

        var second = await ReadAsync(await client.PostAsJsonAsync($"{PathOf(created)}/versions", new { definition = changed, reason = "Limite più alto", baseVersion = 1 }));
        Assert.Equal(80, second.GetProperty("limits").GetProperty("maxAmount").GetDecimal());
        var refused = await client.PostAsJsonAsync($"{PathOf(created)}/versions", new { definition = changed, reason = "Tardi", baseVersion = 1 });
        await OrgTeamHttp.AssertProblemAsync(refused, HttpStatusCode.Conflict, "flow_version_conflict");

        var restored = await ReadAsync(await client.PostAsJsonAsync($"{PathOf(created)}/restore", new { version = 1 }));
        Assert.Equal(1, restored.GetProperty("version").GetInt32());
        Assert.Equal(60, restored.GetProperty("limits").GetProperty("maxAmount").GetDecimal());
        Assert.Equal([1], restored.GetProperty("versions").EnumerateArray().Where(v => v.GetProperty("active").GetBoolean()).Select(v => v.GetProperty("number").GetInt32()));
    }

    [PostgresTheory]
    [InlineData("""{ "schema": 2, "goal": { "text": "x", "checks": ["steps.completed"] }, "steps": [{ "key": "a", "kind": "agent", "tools": ["inventato.ora"] }], "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" }, "limits": {}, "ask": ["amount.over_limit"] }""", "step.tool_unknown")]
    [InlineData("""{ "schema": 2, "goal": { "text": "x" }, "steps": [{ "key": "a", "kind": "confirm", "message": "Sì?", "sconosciuto": 1 }] }""", "definition.malformed")]
    [InlineData("""{ "schema": 1, "steps": [] }""", "definition.schema_unsupported")]
    public async Task Create_InvalidDefinition_SaysWhatIsWrong(string definition, string code)
    {
        var workspace = await SeedAsync();

        var response = await Client(workspace.OwnerId).PostAsJsonAsync("/api/agents/flows", NewFlow(definition));

        var problem = await ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("agent_flow_definition_invalid", problem.GetProperty("code").GetString());
        Assert.Equal(code, Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task AnotherOrganization_SeesAndTouchesNothing()
    {
        var here = await SeedAsync();
        var there = await SeedAsync();
        var flow = await CreateAsync(Client(here.OwnerId), OneConfirm);
        await ReadAsync(await Client(here.OwnerId).PostAsync($"{PathOf(flow)}/activate", null));
        var runId = await StartAsync(here, flow.GetProperty("id").GetGuid());
        await RunAsync(here, runId);
        var stranger = Client(there.OwnerId);

        Assert.Empty((await ReadAsync(await stranger.GetAsync("/api/agents/flows"))).EnumerateArray());
        Assert.Empty((await ReadAsync(await stranger.GetAsync("/api/agents/runs"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(PathOf(flow))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync(PathOf(flow))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"{PathOf(flow)}/pause", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/agents/runs/{runId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/agents/runs/{runId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"{PathOf(flow)}/run", new { subjectType = "booking", subjectId = here.Booking.Id })).StatusCode);
        Assert.Equal(0, (await ReadAsync(await stranger.GetAsync("/api/agents/overview"))).GetProperty("counts").GetProperty("flows").GetInt32());
        var own = await CreateAsync(stranger, OneConfirm);
        await ReadAsync(await stranger.PostAsync($"{PathOf(own)}/activate", null));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"{PathOf(own)}/run", new { subjectType = "booking", subjectId = here.Booking.Id })).StatusCode);
        Assert.Equal(AgentRunStatus.WaitingPerson, (await FindRunAsync(runId)).Status);
    }

    [PostgresFact]
    public async Task Members_ChangeOnlyTheirOwnFlows_AdministratorsChangeThemAll()
    {
        var workspace = await SeedAsync();
        var manager = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var flow = await CreateAsync(Client(manager), OneConfirm);

        Assert.Equal(manager, flow.GetProperty("owner").GetProperty("id").GetString());
        var seen = await Client(colleague).GetAsync(PathOf(flow));
        Assert.True(seen.StatusCode == HttpStatusCode.NotFound || !(await ReadAsync(seen)).GetProperty("canEdit").GetBoolean());
        Assert.Contains((await Client(colleague).PostAsync($"{PathOf(flow)}/activate", null)).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden });
        Assert.Contains((await Client(colleague).DeleteAsync(PathOf(flow))).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden });
        Assert.True((await ReadAsync(await Client(workspace.OwnerId).GetAsync(PathOf(flow)))).GetProperty("canEdit").GetBoolean());
        Assert.Equal("active", (await ReadAsync(await Client(workspace.OwnerId).PostAsync($"{PathOf(flow)}/activate", null))).GetProperty("status").GetString());
    }

    [PostgresFact]
    public async Task MemberNoLongerInTheTeam_HasNoAgents()
    {
        var workspace = await SeedAsync();
        var outside = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"], deactivate: true);

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(outside).GetAsync("/api/agents/flows")).StatusCode);
    }

    [PostgresFact]
    public async Task Run_StartedAskedAndAnswered_FromTheApi()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var flow = await CreateAsync(client, OneConfirm);
        await ReadAsync(await client.PostAsync($"{PathOf(flow)}/activate", null));

        var started = await ReadAsync(await client.PostAsJsonAsync($"{PathOf(flow)}/run", new { subjectType = "booking", subjectId = workspace.Booking.Id }));
        var runId = started.GetProperty("id").GetGuid();
        Assert.Equal("running", started.GetProperty("status").GetString());
        await OrgTeamHttp.AssertProblemAsync(
            await client.PostAsJsonAsync($"{PathOf(flow)}/run", new { subjectType = "booking", subjectId = workspace.Booking.Id }), HttpStatusCode.Conflict, "agent_run_already_active");
        await RunAsync(workspace, runId);

        var overview = await ReadAsync(await client.GetAsync("/api/agents/overview"));
        var question = Assert.Single(overview.GetProperty("questions").EnumerateArray()).GetProperty("question");
        Assert.Equal("Procedo?", question.GetProperty("title").GetString());
        Assert.Equal(["approve", "reject"], question.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("key").GetString()));
        Assert.All(question.GetProperty("options").EnumerateArray(), option => Assert.False(string.IsNullOrWhiteSpace(option.GetProperty("label").GetString())));
        var answer = new { waitId = question.GetProperty("id").GetGuid(), option = "approve" };
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsJsonAsync($"/api/agents/runs/{runId}/answer", new { answer.waitId, option = "forse" }), HttpStatusCode.UnprocessableEntity, "agent_answer_invalid");

        await ReadAsync(await client.PostAsJsonAsync($"/api/agents/runs/{runId}/answer", answer));
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsJsonAsync($"/api/agents/runs/{runId}/answer", answer), HttpStatusCode.Conflict, "agent_question_already_answered");
        await RunAsync(workspace, runId);

        var detail = await ReadAsync(await client.GetAsync($"/api/agents/runs/{runId}"));
        Assert.Equal("done", detail.GetProperty("status").GetString());
        Assert.Equal(1, detail.GetProperty("version").GetInt32());
        Assert.NotEmpty(detail.GetProperty("steps").EnumerateArray());
        Assert.All(detail.GetProperty("steps").EnumerateArray(), step => Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("title").GetString())));
        await Factory.WithDbAsync(async db =>
        {
            var item = await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(i => i.OrgId == workspace.OrgId);
            Assert.Equal((ApprovalStatus.Approved, workspace.OwnerId), (item.Status, item.ApprovedByUserId));
        });
    }

    [PostgresFact]
    public async Task Run_Refused_KeepsWhatThePersonSaid_WhereTheApprovalQueueKeepsIt()
    {
        var workspace = await SeedAsync();
        var answer = await AskedAsync(workspace);

        await ReadAsync(await answer(new { option = "reject", reason = "  Oggi ci pensa Marco\r\n(TEST) " }));

        Assert.Equal((ApprovalStatus.Rejected, "Oggi ci pensa Marco\n(TEST)"), await QueueItemAsync(workspace));
    }

    [PostgresFact]
    public async Task Run_RefusedWithoutSayingWhy_IsStillANo()
    {
        var workspace = await SeedAsync();
        var answer = await AskedAsync(workspace);

        await ReadAsync(await answer(new { option = "reject", reason = "   " }));

        Assert.Equal((ApprovalStatus.Rejected, null), await QueueItemAsync(workspace));
    }

    [PostgresFact]
    public async Task Run_RefusedWithATextTooLong_StaysOpen()
    {
        var workspace = await SeedAsync();
        var answer = await AskedAsync(workspace);

        await OrgTeamHttp.AssertProblemAsync(await answer(new { option = "reject", reason = new string('r', 501) }), HttpStatusCode.BadRequest, "agent_reject_reason_too_long");
        Assert.Equal((ApprovalStatus.Pending, null), await QueueItemAsync(workspace));

        await ReadAsync(await answer(new { option = "reject", reason = new string('r', 500) }));
        Assert.Equal((ApprovalStatus.Rejected, new string('r', 500)), await QueueItemAsync(workspace));
    }

    [PostgresFact]
    public async Task Run_Approved_LeavesOutTheReason()
    {
        var workspace = await SeedAsync();
        var answer = await AskedAsync(workspace);

        await ReadAsync(await answer(new { option = "approve", reason = new string('r', 501) }));

        Assert.Equal((ApprovalStatus.Approved, null), await QueueItemAsync(workspace));
    }

    private async Task<Func<object, Task<HttpResponseMessage>>> AskedAsync(Workspace workspace)
    {
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        await RunAsync(workspace, runId);
        var client = Client(workspace.OwnerId);
        var question = Assert.Single((await ReadAsync(await client.GetAsync("/api/agents/overview"))).GetProperty("questions").EnumerateArray()).GetProperty("question");
        return answer =>
        {
            var body = System.Text.Json.JsonSerializer.SerializeToNode(answer)!.AsObject();
            body["waitId"] = question.GetProperty("id").GetGuid();
            return client.PostAsJsonAsync($"/api/agents/runs/{runId}/answer", body);
        };
    }

    private async Task<(ApprovalStatus Status, string? Reason)> QueueItemAsync(Workspace workspace)
    {
        (ApprovalStatus, string?) found = default;
        await Factory.WithDbAsync(async db =>
        {
            var item = await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(row => row.OrgId == workspace.OrgId);
            found = (item.Status, item.RejectionReason);
        });
        return found;
    }

    [PostgresFact]
    public async Task Run_ApprovedFromTheQueue_GoesOnToo()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        await RunAsync(workspace, runId);
        Guid itemId = default;
        await Factory.WithDbAsync(async db => itemId = (await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(i => i.OrgId == workspace.OrgId)).Id);

        await ReadAsync(await Client(workspace.OwnerId).PostAsJsonAsync($"/api/approval-queue/{itemId}/approve", new { }));

        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
    }

    [PostgresFact]
    public async Task Run_TakenOverAndGivenBack_GoesOnFromWhereItWas()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });
        await TickAsync(workspace, runId);
        await TickAsync(workspace, runId);

        Assert.Equal("handedOver", (await ReadAsync(await client.PostAsync($"/api/agents/runs/{runId}/take-over", null))).GetProperty("status").GetString());
        Assert.Equal(AgentTickResult.Closed, await TickAsync(workspace, runId));
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsync($"/api/agents/runs/{runId}/cancel", null), HttpStatusCode.Conflict, "agent_run_already_ended");
        Assert.Equal("running", (await ReadAsync(await client.PostAsync($"/api/agents/runs/{runId}/resume", null))).GetProperty("status").GetString());
        Factory.Model.WillFinish(workspace.OrgId);

        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Flow_OfSomeoneWhoseNameIsAnAddress_ShowsTheTeamNoAddress()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneAgent);
        var client = Client(await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]));
        await NameAsync(workspace.OwnerId, "rita.bianchi@example.com", string.Empty);

        var listed = (await ReadAsync(await client.GetAsync("/api/agents/flows"))).EnumerateArray().Single(flow => flow.GetProperty("id").GetGuid() == flowId);
        var opened = await ReadAsync(await client.GetAsync($"/api/agents/flows/{flowId}"));

        Assert.All(new[] { listed, opened }, flow =>
        {
            Assert.DoesNotContain("@example.com", flow.GetRawText(), StringComparison.Ordinal);
            Assert.All(new[] { "owner", "createdBy" }, role => Assert.Equal((workspace.OwnerId, "Persona senza nome"), PersonOf(flow, role)));
        });
        Assert.Equal("Persona senza nome", Assert.Single(opened.GetProperty("versions").EnumerateArray()).GetProperty("author").GetString());

        await NameAsync(workspace.OwnerId, "Rita", "Bianchi");
        Assert.Equal((workspace.OwnerId, "Rita Bianchi"), PersonOf(await ReadAsync(await client.GetAsync($"/api/agents/flows/{flowId}")), "owner"));

        static (string? Id, string? Name) PersonOf(JsonElement flow, string role) => (flow.GetProperty(role).GetProperty("id").GetString(), flow.GetProperty(role).GetProperty("name").GetString());
    }

    [PostgresFact]
    public async Task Run_TakenOver_SaysWhoHasIt_InTheListAndInTheDetail()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneAgent);
        var runId = await StartAsync(workspace, flowId);
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        await NameAsync(workspace.OwnerId, "Rita", "Bianchi");
        Assert.Equal([null, null], await AssigneesAsync(workspace.OwnerId, runId));

        var taken = await ReadAsync(await Client(workspace.OwnerId).PostAsync($"/api/agents/runs/{runId}/take-over", null));

        Assert.Equal(("Rita Bianchi", true), AssigneeOf(taken));
        Assert.Equal(["isMe", "name"], taken.GetProperty("assignee").EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal([("Rita Bianchi", true), ("Rita Bianchi", true)], await AssigneesAsync(workspace.OwnerId, runId));
        Assert.Equal([("Rita Bianchi", false), ("Rita Bianchi", false)], await AssigneesAsync(colleague, runId));

        await ReadAsync(await Client(workspace.OwnerId).PostAsync($"/api/agents/runs/{runId}/resume", null));
        Assert.Equal([null, null], await AssigneesAsync(workspace.OwnerId, runId));
    }

    [PostgresFact]
    public async Task Run_TakenOverBySomeoneWhoIsGone_KeepsNoNameAndNoAddress()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        await ReadAsync(await Client(colleague).PostAsync($"/api/agents/runs/{runId}/take-over", null));

        // Who signs up without a name gets the address as the name.
        await NameAsync(colleague, "rita.bianchi@example.com", string.Empty);
        Assert.Equal([(null, false), (null, false)], await AssigneesAsync(workspace.OwnerId, runId));
        Assert.Equal([(null, true), (null, true)], await AssigneesAsync(colleague, runId));

        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IOrgMembershipService>().DeactivateAsync(colleague);
            await services.GetRequiredService<IUserRepository>().DeleteAsync(colleague);
            return true;
        });
        Assert.Equal([(null, false), (null, false)], await AssigneesAsync(workspace.OwnerId, runId));
    }

    [PostgresFact]
    public async Task Runs_TakenOverByMorePeople_ReadTheirNamesOnce()
    {
        var workspace = await SeedAsync();
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        foreach (var person in new[] { workspace.OwnerId, colleague, workspace.OwnerId })
        {
            var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
            await ReadAsync(await Client(person).PostAsync($"/api/agents/runs/{runId}/take-over", null));
        }

        var reads = new UserReads();
        var runs = await InOrgAsync(workspace.OrgId, async services =>
        {
            var watched = new DbContextOptionsBuilder<AppDbContext>(services.GetRequiredService<DbContextOptions<AppDbContext>>()).AddInterceptors(reads).Options;
            await using var db = ActivatorUtilities.CreateInstance<AppDbContext>(services, watched);
            return await ActivatorUtilities.CreateInstance<AgentRunService>(services, db).ListAsync(workspace.OrgId, workspace.OwnerId, new AgentRunFilter(), CancellationToken.None);
        });

        Assert.Equal((3, 2), (runs.Count, runs.Count(run => run.Assignee is { IsMe: true })));
        Assert.Equal(1, reads.Count);
    }

    [PostgresFact]
    public async Task Run_SaysWhatThePersonCanDoWithIt_AsTheActionsAnswer()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneAgent);
        var runId = await StartAsync(workspace, flowId);
        var colleague = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var client = Client(workspace.OwnerId);

        Assert.Equal((false, true), await CanAsync(workspace.OwnerId));
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsync($"/api/agents/runs/{runId}/resume", null), HttpStatusCode.Conflict, "agent_run_not_resumable");

        await ReadAsync(await client.PostAsync($"/api/agents/runs/{runId}/take-over", null));
        Assert.Equal((true, false), await CanAsync(workspace.OwnerId));
        Assert.Equal((false, false), await CanAsync(colleague));
        await OrgTeamHttp.AssertProblemAsync(await Client(colleague).PostAsync($"/api/agents/runs/{runId}/resume", null), HttpStatusCode.Forbidden, "agent_flow_not_yours");

        var another = await StartAsync(workspace, flowId);
        Assert.Equal((false, false), await CanAsync(workspace.OwnerId));
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsync($"/api/agents/runs/{runId}/resume", null), HttpStatusCode.Conflict, "agent_run_already_active");
        await ReadAsync(await client.PostAsync($"/api/agents/runs/{another}/cancel", null));
        Assert.Equal((true, false), await CanAsync(workspace.OwnerId));

        await ReadAsync(await client.PostAsync($"/api/agents/flows/{flowId}/pause", null));
        Assert.Equal((false, false), await CanAsync(workspace.OwnerId));
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsync($"/api/agents/runs/{runId}/resume", null), HttpStatusCode.Conflict, "agent_flow_not_active");

        async Task<(bool Resume, bool Cancel)> CanAsync(string userId)
        {
            var run = await ReadAsync(await Client(userId).GetAsync($"/api/agents/runs/{runId}"));
            return (run.GetProperty("canResume").GetBoolean(), run.GetProperty("canCancel").GetBoolean());
        }
    }

    [PostgresFact]
    public async Task Question_AboutAnAmount_SaysInWhichCurrency()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var overLimit = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Bianchi", amount = 90 });
        await RunAsync(workspace, overLimit);
        var yesOrNo = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        await RunAsync(workspace, yesOrNo);

        var input = (await QuestionAsync(overLimit)).GetProperty("input");

        Assert.Equal(("amount", 90m, "EUR"), (input.GetProperty("kind").GetString(), input.GetProperty("value").GetDecimal(), input.GetProperty("currency").GetString()));
        Assert.Equal(JsonValueKind.Null, (await QuestionAsync(yesOrNo)).GetProperty("input").ValueKind);

        async Task<JsonElement> QuestionAsync(Guid runId) => (await ReadAsync(await client.GetAsync($"/api/agents/runs/{runId}"))).GetProperty("question");
    }

    [PostgresFact]
    public async Task Trial_ShowsWhatItWouldDoAndDoesNothing()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var flow = await CreateAsync(client);
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 90 });
        Factory.Model.WillFinish(workspace.OrgId);

        var trial = await ReadAsync(await client.PostAsJsonAsync($"{PathOf(flow)}/test", new { subjectId = workspace.Booking.Id }));

        var tried = Assert.Single(trial.GetProperty("cases").EnumerateArray());
        Assert.Equal("ask", tried.GetProperty("outcome").GetString());
        Assert.Equal(1, trial.GetProperty("summary").GetProperty("ask").GetInt32());
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
        Assert.Empty(await RunsOfAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Patch_ChangesOnlyWhatItSays()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var flow = await CreateAsync(client, propertyIds: new[] { workspace.Property.Id });

        var renamed = await ReadAsync(await client.PatchAsJsonAsync(PathOf(flow), new { name = "Nome nuovo" }));
        Assert.Equal("Nome nuovo", renamed.GetProperty("name").GetString());
        Assert.Equal([workspace.Property.Id], renamed.GetProperty("propertyIds").EnumerateArray().Select(id => id.GetGuid()));

        var everywhere = await ReadAsync(await client.PatchAsync(PathOf(flow), JsonContent.Create(Json("""{ "propertyIds": null, "autonomy": "ask" }"""))));
        Assert.Equal(JsonValueKind.Null, everywhere.GetProperty("propertyIds").ValueKind);
        Assert.Equal("ask", everywhere.GetProperty("autonomy").GetString());
        var other = await SeedAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PatchAsJsonAsync(PathOf(flow), new { propertyIds = new[] { other.Property.Id } })).StatusCode);
    }

    [PostgresFact]
    public async Task Settings_KeepWhatIsNotSentAndShowTheCredit()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IAgentTokenLedger>().RecordAsync(workspace.OrgId, AgentTokenPurposes.Agents, 120, CancellationToken.None);
            await services.GetRequiredService<IAgentTokenLedger>().RecordAsync(workspace.OrgId, AgentTokenPurposes.Updates, 30, CancellationToken.None);
            return true;
        });

        var before = await ReadAsync(await client.GetAsync("/api/agents/settings"));
        var saved = await ReadAsync(await client.PutAsJsonAsync("/api/agents/settings", new { defaultMaxAmount = 75 }));

        Assert.Equal(75, saved.GetProperty("defaultMaxAmount").GetDecimal());
        Assert.Equal(before.GetProperty("defaultAutonomy").GetString(), saved.GetProperty("defaultAutonomy").GetString());
        Assert.Equal((120, 30), (saved.GetProperty("credit").GetProperty("agents").GetInt64(), saved.GetProperty("credit").GetProperty("updates").GetInt64()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync("/api/agents/settings", new { defaultMaxAmount = -1 })).StatusCode);
    }

    [PostgresFact]
    public async Task MemberRemoved_TheirFlowsPassToAnAdministratorAndGoOn()
    {
        var workspace = await SeedAsync();
        var manager = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var administrator = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        var flowId = await ActiveFlowAsync(workspace with { OwnerId = manager }, OneConfirm);
        var runId = await StartAsync(workspace, flowId);

        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IOrgMembershipService>().DeactivateAsync(manager);
            return true;
        });

        await Factory.WithDbAsync(async db =>
        {
            var flow = await db.AgentFlows.IgnoreQueryFilters().SingleAsync(f => f.Id == flowId);
            Assert.Equal((administrator, AgentFlowStatus.Active), (flow.OwnerUserId, flow.Status));
            Assert.True(await db.InAppNotifications.IgnoreQueryFilters().AnyAsync(n => n.UserId == administrator && n.Type == AgentNotificationTypes.OwnerChanged));
        });
        var run = await RunAsync(workspace, runId);
        Assert.Equal((AgentRunStatus.WaitingPerson, administrator), (run.Status, run.OwnerUserId));
    }

    [PostgresFact]
    public async Task MemberWithSomeHousesRemoved_TheirFlowGoesOnWhereItWorked_NotEverywhere()
    {
        var workspace = await SeedAsync();
        var helper = await HelperOfTheHouseAsync(workspace);
        var administrator = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        var flowId = await ActiveFlowAsync(workspace with { OwnerId = helper }, OneConfirm);

        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IOrgMembershipService>().DeactivateAsync(helper);
            return true;
        });

        await Factory.WithDbAsync(async db =>
        {
            var flow = await db.AgentFlows.IgnoreQueryFilters().SingleAsync(f => f.Id == flowId);
            Assert.Equal(administrator, flow.OwnerUserId);
            Assert.Equal([workspace.Property.Id], flow.PropertyIds);
        });
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerLosesAHouseTheFlowNames_TheFlowPassesToAnAdministratorAndGoesOn(bool caseAlreadyOpen)
    {
        var workspace = await SeedAsync();
        var helper = await HelperOfTheHouseAsync(workspace);
        var administrator = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        var flowId = await ActiveFlowAsync(workspace with { OwnerId = helper }, OneConfirm);
        await Factory.WithDbAsync(db => db.AgentFlows.IgnoreQueryFilters().Where(f => f.Id == flowId)
            .ExecuteUpdateAsync(set => set.SetProperty(f => f.PropertyIds, new[] { workspace.Property.Id })));
        var opened = caseAlreadyOpen ? await StartAsync(workspace, flowId) : Guid.Empty;

        await LoseTheHouseAsync(helper);
        var run = await RunAsync(workspace, caseAlreadyOpen ? opened : await StartAsync(workspace, flowId));

        Assert.Equal((AgentRunStatus.WaitingPerson, administrator), (run.Status, run.OwnerUserId));
        await Factory.WithDbAsync(async db =>
        {
            var flow = await db.AgentFlows.IgnoreQueryFilters().SingleAsync(f => f.Id == flowId);
            Assert.Equal((administrator, AgentFlowStatus.Active), (flow.OwnerUserId, flow.Status));
            Assert.Contains("non ha più i permessi", (await db.AgentFlowNotices.IgnoreQueryFilters().SingleAsync(n => n.FlowId == flowId)).ItemsJson, StringComparison.Ordinal);
            Assert.True(await db.InAppNotifications.IgnoreQueryFilters().AnyAsync(n => n.UserId == administrator && n.Type == AgentNotificationTypes.OwnerChanged));
        });
    }

    [PostgresFact]
    public async Task OwnerLosesAHouse_OfAFlowThatFollowsTheirHouses_TheCaseGoesToAnAdministrator_AndTheFlowStaysTheirs()
    {
        var workspace = await SeedAsync();
        var helper = await HelperOfTheHouseAsync(workspace);
        var administrator = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Admin, ["short-rent"]);
        var flowId = await ActiveFlowAsync(workspace with { OwnerId = helper }, OneConfirm);
        var runId = await StartAsync(workspace, flowId);

        await LoseTheHouseAsync(helper);
        var run = await RunAsync(workspace, runId);
        var later = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentRunStarter>().StartAsync(
            new AgentRunRequest(workspace.OrgId, flowId, new AgentSubject(AgentSubjectTypes.Booking, workspace.Booking.Id), AgentTriggerKind.Request, $"request:{Guid.NewGuid():N}"),
            CancellationToken.None));

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.OwnerNoAccess, administrator), (run.Status, run.StatusCode, run.OwnerUserId));
        Assert.Equal(AgentRunStartOutcome.NotAvailable, later.Outcome);
        await Factory.WithDbAsync(async db =>
        {
            var flow = await db.AgentFlows.IgnoreQueryFilters().SingleAsync(f => f.Id == flowId);
            Assert.Equal((helper, AgentFlowStatus.Active), (flow.OwnerUserId, flow.Status));
            Assert.Null(flow.PropertyIds);
            Assert.True(await db.InAppNotifications.IgnoreQueryFilters().AnyAsync(n => n.UserId == administrator && n.Type == AgentNotificationTypes.HandedOver && n.EntityId == runId));
        });
    }

    private async Task<string> HelperOfTheHouseAsync(Workspace workspace)
    {
        var userId = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await Factory.WithDbAsync(async db =>
        {
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(member => member.UserId == userId)).PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = workspace.OrgId, UserId = userId, PropertyId = workspace.Property.Id });
            await db.SaveChangesAsync();
        });
        await ForgetAsync(userId);
        return userId;
    }

    private async Task LoseTheHouseAsync(string userId)
    {
        await Factory.WithDbAsync(db => db.PropertyMemberAccesses.IgnoreQueryFilters().Where(access => access.UserId == userId).ExecuteDeleteAsync());
        await ForgetAsync(userId);
    }

    private async Task ForgetAsync(string userId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IUserAuthorizationCache>().Invalidate(userId);
    }

    [PostgresFact]
    public async Task OwnerLosesThePermission_TheChosenActionIsNotDone()
    {
        var workspace = await SeedAsync();
        var manager = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace with { OwnerId = manager }, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });
        await TickAsync(workspace, runId);

        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IOrgMembershipService>().ChangeRoleAsync(manager, OrgRole.Accountant);
            return true;
        });
        var run = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.HandedOver, run.Status);
        Assert.Contains(run.StatusCode, new[] { AgentReasons.ToolForbidden, AgentReasons.OwnerNoAccess });
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    private sealed class UserReads : DbCommandInterceptor
    {
        private int _count;

        public int Count => _count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"Users\"", StringComparison.Ordinal))
                Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

public class AgentEngineOffPostgresTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    [PostgresTheory]
    [InlineData("GET", "/api/agents/overview")]
    [InlineData("GET", "/api/agents/flows")]
    [InlineData("POST", "/api/agents/flows")]
    [InlineData("GET", "/api/agents/runs")]
    [InlineData("GET", "/api/agents/settings")]
    public async Task FlagOff_EveryAddressIsNotFound(string method, string path)
    {
        var (ownerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var client = factory.CreateAuthenticatedClient(ownerId, "PropertyOwner,PropertyManager");
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
            request.Content = JsonContent.Create(new { });

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request)).StatusCode);
    }

    [PostgresFact]
    public async Task FlagOff_NothingStartsAndNoJobIsQueued()
    {
        factory.BackgroundJobClientMock.Invocations.Clear();
        await using var scope = factory.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<AgentSweepJob>().ExecuteAsync(CancellationToken.None);
        var start = await scope.ServiceProvider.GetRequiredService<IAgentRunStarter>().StartAsync(
            new AgentRunRequest(Guid.NewGuid(), Guid.NewGuid(), new AgentSubject(AgentSubjectTypes.Booking, Guid.NewGuid()), AgentTriggerKind.Request, "request:1"), CancellationToken.None);

        Assert.Equal(AgentRunStartOutcome.NotAvailable, start.Outcome);
        factory.BackgroundJobClientMock.Verify(client => client.Create(It.Is<Job>(job => job.Type == typeof(AgentRunJob)), It.IsAny<IState>()), Times.Never());
    }
}
