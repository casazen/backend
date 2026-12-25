using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Http;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Automation;

[Collection(AutomationCollection.Name)]
public class AgentWebhookStepPostgresTests(AutomationWorld world) : AutomationTestBase(world)
{
    private const string Targets = "/api/agents/webhook-targets";

    private const string GuestData = "return { ospite: 'Maria Rossi', email: 'maria.rossi@example.com', telefono: '+39 333 1234567', nota: 'Anna Verdi arriva tardi', lenzuola: 4 };";

    private static string Notify(string host) => $$"""
        {
          "schema": 2,
          "goal": { "text": "La lavanderia lo sa" },
          "steps": [
            { "key": "conti", "kind": "script", "script": "conti" },
            { "key": "avviso", "kind": "webhook", "target": "{{host}}", "after": ["conti"], "input": ["conti"] }
          ],
          "limits": { "maxSteps": 12, "maxTokens": 0, "currency": "EUR" }
        }
        """;

    private static AgentScriptDraft Script(string code) => new("conti", code, "Conta le lenzuola.", ["test.look"]);

    private async Task<Guid> TargetAsync(Workspace workspace, string host, bool confirmed = true, bool guests = false)
    {
        var client = Client(workspace.OwnerId);
        var added = await ReadAsync(await client.PostAsJsonAsync(Targets, new { host }));
        var id = added.GetProperty("id").GetGuid();
        if (confirmed)
            await ReadAsync(guests ? await client.PostAsJsonAsync($"{Targets}/{id}/confirm", new { includesGuests = true }) : await client.PostAsync($"{Targets}/{id}/confirm", null));
        return id;
    }

    private Task<Guid> FlowAsync(Workspace workspace, string host, AgentAutonomy autonomy = AgentAutonomy.WithinLimits, string code = GuestData) =>
        ScriptedFlowAsync(workspace, Notify(host), autonomy, Script(code));

    [PostgresFact]
    public async Task Webhook_ToAConfirmedAddress_IsSentOnceSignedAndWithoutTheGuests()
    {
        var workspace = await SeedAsync();
        var host = NewHost();
        var targetId = await TargetAsync(workspace, host);
        var secret = (await ReadAsync(await Client(workspace.OwnerId).PostAsync($"{Targets}/{targetId}/secret", null))).GetProperty("secret").GetString()!;

        var run = await RunAsync(workspace, await StartAsync(workspace, await FlowAsync(workspace, host)));

        Assert.Equal(AgentRunStatus.Done, run.Status);
        var message = Assert.Single(World.Receiver.MessagesTo(host));
        Assert.Equal((secret, $"https://{host}/"), (message.Secret, message.Url));
        var text = Encoding.UTF8.GetString(message.Body.Span);
        Assert.DoesNotContain("Rossi", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("maria", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Verdi", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1234567", text, StringComparison.Ordinal);
        var body = Json(text);
        Assert.Equal((message.Id, "flow.step", "avviso"), (body.GetProperty("id").GetString(), body.GetProperty("type").GetString(), body.GetProperty("step").GetString()));
        Assert.Equal(4, body.GetProperty("data").GetProperty("conti").GetProperty("lenzuola").GetInt32());
        Assert.Equal(workspace.Booking.Id, body.GetProperty("case").GetProperty("bookingId").GetGuid());
    }

    [PostgresFact]
    public async Task Webhook_WithTheGuestsConfirmedApart_CarriesThem()
    {
        var workspace = await SeedAsync();
        var host = NewHost();
        await TargetAsync(workspace, host, guests: true);

        await RunAsync(workspace, await StartAsync(workspace, await FlowAsync(workspace, host)));

        var data = Json(Encoding.UTF8.GetString(Assert.Single(World.Receiver.MessagesTo(host)).Body.Span)).GetProperty("data").GetProperty("conti");
        Assert.Equal(("Maria Rossi", "maria.rossi@example.com"), (data.GetProperty("ospite").GetString(), data.GetProperty("email").GetString()));
    }

    [PostgresFact]
    public async Task Webhook_ToAnAddressNobodyConfirmedOrThatWasRemoved_SendsNothing()
    {
        var workspace = await SeedAsync();
        var (waiting, removed) = (NewHost(), NewHost());
        await TargetAsync(workspace, waiting, confirmed: false);
        var removedId = await TargetAsync(workspace, removed);
        var removedFlow = await FlowAsync(workspace, removed);
        Assert.Equal(HttpStatusCode.NoContent, (await Client(workspace.OwnerId).DeleteAsync($"{Targets}/{removedId}")).StatusCode);

        var notConfirmed = await RunAsync(workspace, await StartAsync(workspace, await FlowAsync(workspace, waiting)));
        var gone = await RunAsync(workspace, await StartAsync(workspace, removedFlow));

        Assert.Equal((AgentRunStatus.HandedOver, AgentWebhookReasons.NotConfirmed), (notConfirmed.Status, notConfirmed.StatusCode));
        Assert.Equal((AgentRunStatus.HandedOver, AgentWebhookReasons.TargetMissing), (gone.Status, gone.StatusCode));
        Assert.Empty(World.Receiver.MessagesTo(waiting));
        Assert.Empty(World.Receiver.MessagesTo(removed));
    }

    [PostgresFact]
    public async Task Webhook_OfAnotherOrganization_IsNotAnAddressOfThisOne()
    {
        var (here, there) = (await SeedAsync(), await SeedAsync());
        var host = NewHost();
        await TargetAsync(there, host);

        var run = await RunAsync(here, await StartAsync(here, await FlowAsync(here, host)));

        Assert.Equal(AgentWebhookReasons.TargetMissing, run.StatusCode);
        Assert.Empty(World.Receiver.MessagesTo(host));
    }

    [PostgresFact]
    public async Task Webhook_InAFlowThatAsks_WaitsForAYes()
    {
        var workspace = await SeedAsync();
        var host = NewHost();
        await TargetAsync(workspace, host);
        var runId = await StartAsync(workspace, await FlowAsync(workspace, host, AgentAutonomy.Ask));

        var asked = await RunAsync(workspace, runId);
        Assert.Equal((AgentRunStatus.WaitingPerson, AgentWebhookReasons.AskToSend), (asked.Status, asked.StatusCode));
        Assert.Empty(World.Receiver.MessagesTo(host));

        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
        Assert.Single(World.Receiver.MessagesTo(host));
    }

    [PostgresFact]
    public async Task Webhook_ServiceThatDoesNotAnswer_IsTriedAgainLaterAndLaterWithTheSameMessage()
    {
        var workspace = await SeedAsync();
        var host = NewHost();
        await TargetAsync(workspace, host);
        World.Receiver.WillAnswer(host, new AgentWebhookAnswer(AgentWebhookOutcome.Unreachable, 503), new AgentWebhookAnswer(AgentWebhookOutcome.Unreachable));
        var runId = await StartAsync(workspace, await FlowAsync(workspace, host));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var run = await RunAsync(workspace, runId);
            Assert.Equal((AgentRunStatus.Waiting, AgentWebhookReasons.Retrying), (run.Status, run.StatusCode));

            Factory.Clock.Advance(WebhookStepExecutor.Pauses[attempt] - TimeSpan.FromSeconds(1));
            await SweepAsync();
            await RunAsync(workspace, runId);
            Assert.Equal(attempt + 1, World.Receiver.MessagesTo(host).Count);
            Factory.Clock.Advance(TimeSpan.FromSeconds(1));
            await SweepAsync();
        }

        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
        var messages = World.Receiver.MessagesTo(host);
        Assert.Equal(3, messages.Count);
        Assert.Single(messages.Select(message => message.Id).Distinct());
        Assert.Single(messages.Select(message => Encoding.UTF8.GetString(message.Body.Span)).Distinct());
    }

    [PostgresFact]
    public async Task Webhook_ServiceThatNeverAnswers_IsLeftToThePerson()
    {
        var workspace = await SeedAsync();
        var host = NewHost();
        await TargetAsync(workspace, host);
        World.Receiver.WillAnswer(host, [.. Enumerable.Repeat(new AgentWebhookAnswer(AgentWebhookOutcome.Unreachable), 20)]);
        var runId = await StartAsync(workspace, await FlowAsync(workspace, host));

        var run = await RunAsync(workspace, runId);
        for (var attempt = 0; run.Status == AgentRunStatus.Waiting && attempt < 10; attempt++)
        {
            Factory.Clock.Advance(TimeSpan.FromHours(6));
            await SweepAsync();
            run = await RunAsync(workspace, runId);
        }

        Assert.Equal((AgentRunStatus.HandedOver, AgentWebhookReasons.Unreachable), (run.Status, run.StatusCode));
        Assert.Equal(WebhookStepExecutor.Pauses.Count + 1, World.Receiver.MessagesTo(host).Count);
    }

    [PostgresTheory]
    [InlineData(AgentWebhookOutcome.Blocked, AgentWebhookReasons.AddressBlocked)]
    [InlineData(AgentWebhookOutcome.Redirected, AgentWebhookReasons.Redirected)]
    [InlineData(AgentWebhookOutcome.Refused, AgentWebhookReasons.Refused)]
    public async Task Webhook_ThatCannotArrive_SaysWhy(AgentWebhookOutcome outcome, string reason)
    {
        var workspace = await SeedAsync();
        var host = NewHost();
        await TargetAsync(workspace, host);
        World.Receiver.WillAnswer(host, new AgentWebhookAnswer(outcome, 400));

        var run = await RunAsync(workspace, await StartAsync(workspace, await FlowAsync(workspace, host)));

        Assert.Equal((AgentRunStatus.HandedOver, reason), (run.Status, run.StatusCode));
        Assert.Single(World.Receiver.MessagesTo(host));
    }

    [PostgresFact]
    public async Task Webhook_InATestOnlyFlowOrWithTheFlagOff_SendsNothing()
    {
        var workspace = await SeedAsync();
        var host = NewHost();
        await TargetAsync(workspace, host);

        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, await StartAsync(workspace, await FlowAsync(workspace, host, AgentAutonomy.TestOnly)))).Status);
        var runId = await StartAsync(workspace, await FlowAsync(workspace, host));
        await World.WithoutAsync(FeatureFlags.AgentWebhooks, async () =>
        {
            var run = await RunAsync(workspace, runId);
            Assert.Equal((AgentRunStatus.HandedOver, AgentWebhookReasons.Off), (run.Status, run.StatusCode));
            Assert.Equal(HttpStatusCode.NotFound, (await Client(workspace.OwnerId).GetAsync(Targets)).StatusCode);
        });

        Assert.Empty(World.Receiver.MessagesTo(host));
    }

    [PostgresFact]
    public async Task Targets_FromAddToRemove_HaveTheShapeThePagesRead()
    {
        var workspace = await SeedAsync();
        var client = Client(workspace.OwnerId);
        var host = NewHost();

        var added = await ReadAsync(await client.PostAsJsonAsync(Targets, new { host = $" https://{host.ToUpperInvariant()}/arrivi " }));
        Assert.Equal(host, added.GetProperty("host").GetString());
        Assert.Equal(JsonValueKind.Null, added.GetProperty("confirmedAt").ValueKind);
        var id = added.GetProperty("id").GetGuid();
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsJsonAsync(Targets, new { host }), HttpStatusCode.Conflict, "agent_webhook_target_known");

        var confirmed = await ReadAsync(await client.PostAsync($"{Targets}/{id}/confirm", null));
        Assert.NotEqual(JsonValueKind.Null, confirmed.GetProperty("confirmedAt").ValueKind);
        Assert.False(confirmed.GetProperty("includesGuests").GetBoolean());

        var secret = (await ReadAsync(await client.PostAsync($"{Targets}/{id}/secret", null))).GetProperty("secret").GetString()!;
        Assert.True(WebhookSignature.HasUsableKey(secret));
        var list = await (await client.GetAsync(Targets)).Content.ReadAsStringAsync();
        Assert.Single(Json(list).EnumerateArray());
        Assert.DoesNotContain(secret, list, StringComparison.Ordinal);
        Assert.DoesNotContain("whsec", added.GetRawText() + confirmed.GetRawText() + list, StringComparison.Ordinal);

        var flowId = await FlowAsync(workspace, host);
        var webhook = Assert.Single((await ReadAsync(await client.GetAsync($"/api/agents/flows/{flowId}"))).GetProperty("webhooks").EnumerateArray());
        Assert.Equal(("avviso", host, true), (webhook.GetProperty("stepKey").GetString(), webhook.GetProperty("host").GetString(), webhook.GetProperty("confirmed").GetBoolean()));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Targets}/{id}")).StatusCode);
        Assert.Empty((await ReadAsync(await client.GetAsync(Targets))).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Targets}/{id}/confirm", null)).StatusCode);
    }

    [PostgresTheory]
    [InlineData("")]
    [InlineData("http://lavanderia.example.com")]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.8")]
    [InlineData("169.254.169.254")]
    [InlineData("[::1]")]
    [InlineData("93.184.215.14")]
    [InlineData("localhost")]
    [InlineData("api.internal")]
    [InlineData("https://lavanderia.example.com:22/")]
    [InlineData("https://user:pass@lavanderia.example.com/")]
    public async Task Targets_AddressThatIsNotAPublicName_IsRefused(string host)
    {
        var workspace = await SeedAsync();

        var response = await Client(workspace.OwnerId).PostAsJsonAsync(Targets, new { host });

        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.UnprocessableEntity });
        Assert.Equal("agent_webhook_address_invalid", Json(await response.Content.ReadAsStringAsync()).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Targets_AreOfTheAdministratorsOfTheOrganization()
    {
        var (here, there) = (await SeedAsync(), await SeedAsync());
        var id = await TargetAsync(here, NewHost(), confirmed: false);
        var helper = Client(await OrgTeamHttp.AddMemberAsync(Factory, here.OrgId, OrgRole.Collaborator, ["short-rent"]));

        foreach (var call in new Func<HttpClient, Task<HttpResponseMessage>>[]
                 {
                     client => client.PostAsync($"{Targets}/{id}/confirm", null), client => client.PostAsync($"{Targets}/{id}/secret", null), client => client.DeleteAsync($"{Targets}/{id}"),
                 })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await call(helper)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await call(Client(there.OwnerId))).StatusCode);
        }

        await Factory.WithDbAsync(async db =>
        {
            var target = await db.AgentWebhookTargets.IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.Id == id);
            Assert.Equal(AgentWebhookTargetStatus.Pending, target.Status);
        });
    }
}
