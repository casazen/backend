using System.Net;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Observability;

public class AgentHealthPostgresTests(AgentObservabilityFactory factory) : AgentObservabilityTestBase(factory)
{
    private const string Root = "/api/admin/agents";

    [PostgresFact]
    public async Task Health_RunsThatEndedInDifferentWays_AreCountedWithoutAWordOfThem()
    {
        var workspace = await SeedAsync();
        var agent = await ActiveFlowAsync(workspace, OneAgent, name: "Pulizie di Villa Segreta");
        Factory.Model.WillCall(workspace.OrgId, "test.look", new { day = "domani" });
        Factory.Model.WillFinish(workspace.OrgId, summary: "Ho scritto a Zenobia");
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, await StartAsync(workspace, agent))).Status);

        Factory.Model.WillCall(workspace.OrgId, "test.unknown", new { });
        Factory.Model.WillAnswer(workspace.OrgId, AgentModelReplyKind.Unavailable, configured: false);
        var failed = await RunAsync(workspace, await StartAsync(workspace, agent));
        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.AiUnavailable), (failed.Status, failed.StatusCode));

        var question = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        await RunAsync(workspace, question);
        await AnswerAsync(workspace, question, AgentAnswerOptions.Approve);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, question)).Status);

        await AddCallsAsync(workspace.OrgId, 9);
        await AddCallsAsync(workspace.OrgId, 1, call => (call.Outcome, call.ReasonCode, call.Tokens) = (AgentStepOutcome.Failed, AgentModelReasons.InvalidAnswer, 0));

        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var health = await GetAsync("health?period=day");

        var totals = health.GetProperty("totals");
        Assert.Equal((3, 1, 1, 1, 0, 0), (Int(totals, "runs"), Int(totals, "alone"), Int(totals, "withPerson"), Int(totals, "failed"), Int(totals, "running"), Int(totals, "stuck")));
        Assert.Equal(0, Int(health.GetProperty("previous"), "runs"));
        Assert.Equal([(AgentReasons.AiUnavailable, 1)], health.GetProperty("reasons").EnumerateArray().Select(reason => (reason.GetProperty("code").GetString(), Int(reason, "count"))));
        var look = health.GetProperty("tools").EnumerateArray().Single(tool => tool.GetProperty("tool").GetString() == "test.look");
        Assert.Equal((1, 0), (Int(look, "calls"), Int(look, "failures")));
        Assert.Equal(3, health.GetProperty("flows").EnumerateArray().Sum(flow => Int(flow, "runs")));
        var model = Assert.Single(health.GetProperty("models").EnumerateArray());
        Assert.Equal(("deepseek", "simulated", 10, 900, 1), (model.GetProperty("provider").GetString(), model.GetProperty("model").GetString(), Int(model, "calls"), Int(model, "tokens"), Int(model, "errors")));
        Assert.InRange(Int(model, "p95Ms"), Int(model, "medianMs"), 900);
        Assert.Equal(1, Int(health.GetProperty("guardrails"), "invalidAnswers"));
        Assert.Equal(["aiProvider", "scripts", "webhooks", "portals"], health.GetProperty("services").EnumerateArray().Select(service => service.GetProperty("key").GetString()));

        var text = health.GetRawText();
        foreach (var secret in new[] { "Villa Segreta", "Zenobia", "domani", workspace.OrgId.ToString(), workspace.OwnerId, workspace.Property.Id.ToString(), workspace.Property.Name })
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Runs_ByHowTheyWent_ShowsCodesAndWhereToLook()
    {
        var workspace = await SeedAsync();
        var flow = await ActiveFlowAsync(workspace, OneAgent, name: "Pulizie di Villa Segreta");
        const string Trace = "4bf92f3577b34da6a3ce929d0e0e4736";
        var failed = await AddRunAsync(workspace, flow, run => (run.Status, run.StatusCode, run.TraceParent) = (AgentRunStatus.HandedOver, AgentReasons.StepLimit, $"00-{Trace}-00f067aa0ba902b7-00"));
        var asked = await AddRunAsync(workspace, flow, run => (run.Status, run.StatusCode) = (AgentRunStatus.HandedOver, "supplier.none_free"));
        var approved = await AddRunAsync(workspace, flow, run => run.WithPerson = true);
        var alone = await AddRunAsync(workspace, flow, _ => { });
        var stuck = await AddRunAsync(workspace, flow, run => (run.Status, run.EndedAt, run.NextStepAt) = (AgentRunStatus.Running, null, Now.AddHours(-2)));
        await AddRunAsync(workspace, flow, run => (run.Status, run.EndedAt, run.NextStepAt) = (AgentRunStatus.Running, null, Now.AddMinutes(-1)));

        Assert.Equal([failed.Id], await IdsAsync("runs?status=failed"));
        Assert.Equal(new[] { asked.Id, approved.Id }.Order(), (await IdsAsync("runs?status=withPerson")).Order());
        Assert.Equal([stuck.Id], await IdsAsync("runs?status=stuck"));

        var page = await GetAsync("runs?page=2&pageSize=4");
        Assert.Equal((6, 2), (Int(page, "total"), page.GetProperty("items").GetArrayLength()));

        var shown = (await GetAsync("runs?status=failed")).GetProperty("items")[0];
        Assert.Equal(
            (workspace.OrgId, flow, "handedOver", AgentReasons.StepLimit, Trace, $"https://grafana.example/trace/{Trace}"),
            (shown.GetProperty("workspaceId").GetGuid(), shown.GetProperty("flowId").GetGuid(), shown.GetProperty("status").GetString(), shown.GetProperty("code").GetString(),
                shown.GetProperty("traceId").GetString(), shown.GetProperty("traceUrl").GetString()));
        Assert.DoesNotContain("Villa Segreta", shown.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, (await GetAsync("runs")).GetProperty("items").EnumerateArray().Single(run => run.GetProperty("id").GetGuid() == alone.Id).GetProperty("traceUrl").ValueKind);
    }

    [PostgresFact]
    public async Task Versions_OfAFlow_CompareHowEachOneWent()
    {
        var workspace = await SeedAsync();
        var flow = await ActiveFlowAsync(workspace, OneAgent);
        await AddRunAsync(workspace, flow, run => run.TokensUsed = 300);
        await AddRunAsync(workspace, flow, run => (run.Status, run.StatusCode, run.TokensUsed) = (AgentRunStatus.Failed, AgentReasons.StepError, 100));

        var versions = await GetAsync($"versions/{flow}");

        var only = Assert.Single(versions.EnumerateArray());
        Assert.Equal((1, 2, 1, 1, 200), (Int(only, "number"), Int(only, "runs"), Int(only, "alone"), Int(only, "failed"), Int(only, "tokensPerRun")));
        Assert.True(only.GetProperty("active").GetBoolean());
        using var staff = Observed.Staff();
        using var missing = await staff.GetAsync($"{Root}/versions/{Guid.NewGuid()}");
        Assert.Equal("agent_flow_not_found", (await ReadAsync(missing, HttpStatusCode.NotFound)).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Services_ProviderThatDoesNotAnswer_IsDownAndSaysWhy()
    {
        var workspace = await SeedAsync();
        await AddCallsAsync(workspace.OrgId, 4, call => (call.Outcome, call.ReasonCode) = (AgentStepOutcome.Failed, AgentModelReasons.ProviderTimeout));

        var services = (await GetAsync("health")).GetProperty("services").EnumerateArray()
            .ToDictionary(service => service.GetProperty("key").GetString()!, service => (service.GetProperty("status").GetString(), service.GetProperty("reasonCode").GetString()));

        // In the tests no provider is configured: what is not there cannot be down.
        Assert.Equal(("off", "not_configured"), services["aiProvider"]);
        Assert.Equal(("off", "flag_off"), services["scripts"]);
        Assert.Equal(("off", "flag_off"), services["webhooks"]);
    }

    [PostgresFact]
    public async Task Services_BrowserThatOpensNoSite_IsDownAlsoWithoutAnAccess()
    {
        var workspace = await SeedAsync();
        await Observed.WithAsync(FeatureFlags.AgentBrowser, async () =>
        {
            Assert.Equal(("off", "not_used"), await PortalsAsync());
            await Factory.WithDbAsync(async db =>
            {
                db.PortalConnections.Add(new PortalConnection
                {
                    OrgId = workspace.OrgId,
                    PortalKey = "portale-prova",
                    Label = "Portale TEST",
                    Status = PortalConnectionStatus.Connected,
                    CreatedByUserId = workspace.OwnerId,
                    CreatedAt = Now,
                    UpdatedAt = Now,
                });
                await db.SaveChangesAsync();
            });
            Assert.Equal(("ok", "no_recent_calls"), await PortalsAsync());

            await AddCallsAsync(workspace.OrgId, 10, call =>
                (call.Kind, call.Tool, call.Provider, call.Model, call.Outcome, call.ReasonCode, call.Tokens) = (AgentCallKind.Tool, "portal.read", null, null, AgentStepOutcome.Failed, PortalReasons.BrowserFailed, 0));

            Assert.Equal(("down", "portal_failures"), await PortalsAsync());
        });

        async Task<(string?, string?)> PortalsAsync()
        {
            var portals = (await GetAsync("health?period=day")).GetProperty("services").EnumerateArray().Single(service => service.GetProperty("key").GetString() == "portals");
            return (portals.GetProperty("status").GetString(), portals.GetProperty("reasonCode").GetString());
        }
    }

    [PostgresTheory]
    [InlineData("health?period=year")]
    [InlineData("runs?status=perfect")]
    [InlineData("runs?period=7")]
    public async Task Filters_NotInTheList_AreRefused(string address)
    {
        using var staff = Observed.Staff();
        using var answer = await staff.GetAsync($"{Root}/{address}");

        Assert.Equal("agent_filter_invalid", (await ReadAsync(answer, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task EveryAddress_IsOnlyForTheStaffWithTheFunctionOn()
    {
        var workspace = await SeedAsync();
        string[] addresses = ["health", "runs", $"versions/{Guid.NewGuid()}", "evaluations", $"evaluations/{Guid.NewGuid()}"];
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);
        using var nobody = Factory.CreateClient();
        using var staff = Observed.Staff();

        foreach (var address in addresses)
        {
            using var asHost = await host.GetAsync($"{Root}/{address}");
            using var asNobody = await nobody.GetAsync($"{Root}/{address}");
            Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized), (asHost.StatusCode, asNobody.StatusCode));
        }

        foreach (var flag in new[] { FeatureFlags.AgentObservability, FeatureFlags.StaffConsole })
        {
            await Observed.WithoutAsync(flag, async () =>
            {
                foreach (var address in addresses)
                {
                    using var off = await staff.GetAsync($"{Root}/{address}");
                    Assert.Equal(HttpStatusCode.NotFound, off.StatusCode);
                }
            });
        }
    }

    private async Task<JsonElement> GetAsync(string address)
    {
        using var staff = Observed.Staff();
        using var answer = await staff.GetAsync($"{Root}/{address}");
        return await ReadAsync(answer);
    }

    private async Task<IReadOnlyList<Guid>> IdsAsync(string address) =>
        [.. (await GetAsync(address)).GetProperty("items").EnumerateArray().Select(run => run.GetProperty("id").GetGuid())];

    private static int Int(JsonElement from, string name) => from.GetProperty(name).GetInt32();
}
