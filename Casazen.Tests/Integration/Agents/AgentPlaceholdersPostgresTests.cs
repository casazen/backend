using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>The engine with the real client of the model: only the answers of the provider are written by the test, so what it is sent is what would leave the server.</summary>
public sealed class AgentPlaceholdersFactory : AgentEngineFactory
{
    public ScriptedProvider Provider { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            var options = new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = "test", Model = "placeholders", OpenAiBaseUrl = "https://ai.example/v1" };
            var settings = new Mock<IAiRuntimeSettings>();
            settings.Setup(s => s.Peek()).Returns(options);
            settings.Setup(s => s.GetEffectiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(options);
            services.RemoveAll<IAiRuntimeSettings>();
            services.AddSingleton(settings.Object);
            services.RemoveAll<IAgentModel>();
            services.AddScoped<IAgentModel, AgentModel>();
            services.AddHttpClient(DeepSeekAiProvider.LongCallHttpClientName).ConfigurePrimaryHttpMessageHandler(() => Provider);
            services.AddAgentTool<ArrivalTool>();
        });
    }
}

public sealed class ScriptedProvider : HttpMessageHandler
{
    private readonly ConcurrentQueue<object> _answers = new();

    public ConcurrentQueue<string> Sent { get; } = new();

    public void WillCall(string tool, object arguments) => _answers.Enqueue(new
    {
        finish_reason = "tool_calls",
        message = new
        {
            content = (string?)null,
            tool_calls = new[] { new { id = $"call_{Guid.NewGuid():N}", type = "function", function = new { name = AgentToolSet.WireName(tool), arguments = JsonSerializer.Serialize(arguments) } } },
        },
    });

    public void WillSay(object answer) => _answers.Enqueue(new { finish_reason = "stop", message = new { content = JsonSerializer.Serialize(answer) } });

    protected override void Dispose(bool disposing)
    {
        // Shared by every client of the factory: the factory of the clients must not close it.
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Sent.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
        if (!_answers.TryDequeue(out var answer))
            throw new InvalidOperationException("The test wrote no more answers for the provider.");

        var body = JsonSerializer.Serialize(new { choices = new[] { answer }, usage = new { prompt_tokens = 90, completion_tokens = 10 } });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

public sealed class ArrivalTool(AppDbContext db) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(
        "test.arrival", 1, AgentToolEffect.Read, "property.read", null, """{"type":"object","properties":{"bookingId":{"type":"string"}},"required":["bookingId"],"additionalProperties":false}""",
        AgentConfirmation.Never, "Says who arrives.");

    public async Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        var id = call.Input.GetProperty("bookingId").GetGuid();
        var guest = await db.Bookings.Where(b => b.Id == id).Join(db.Guests, b => b.GuestId, g => g.Id, (_, g) => g.FirstName + " " + g.LastName).SingleAsync(ct);
        return new AgentToolResult(AgentStepOutcome.Ok, "step.done", AgentJson.ToElement(new { guestName = guest, message = "ciao sono maria, arrivo tardi. Scrivimi a maria@example.com" }));
    }
}

public class AgentPlaceholdersPostgresTests(AgentPlaceholdersFactory factory) : AgentEngineTestBase(factory), IClassFixture<AgentPlaceholdersFactory>
{
    private const string TwoAgents = """
        {
          "schema": 2,
          "goal": { "text": "La persona giusta è avvisata", "checks": ["steps.completed"] },
          "steps": [
            { "key": "leggi", "kind": "agent", "agentName": "Arrivi", "tools": ["test.arrival"] },
            { "key": "avvisa", "kind": "agent", "agentName": "Avvisi", "after": ["leggi"], "tools": ["test.order"] }
          ],
          "loop": { "kind": "delegated", "maxAiDecisions": 10, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" },
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["amount.over_limit"]
        }
        """;

    private readonly ScriptedProvider _provider = factory.Provider;

    [PostgresFact]
    public async Task Names_NeverLeaveTheServer_AndComeBackInWhatPeopleAndTheNextStepsRead()
    {
        var workspace = await SeedAsync();
        await Factory.WithDbAsync(async db =>
        {
            var guest = await db.Guests.IgnoreQueryFilters().SingleAsync(g => g.Id == workspace.Booking.GuestId);
            (guest.FirstName, guest.LastName) = ("Maria", "Rossi");
            await db.SaveChangesAsync();
        });
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, TwoAgents));

        _provider.WillCall("test.arrival", new { bookingId = workspace.Booking.Id });
        _provider.WillSay(new { status = "needsPerson", reason = "[ospite_1] arriva tardi", summary = "[ospite_1] arriva tardi: chiedo a [ospite_9] o scrivo a [email]?" });
        var asked = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.WaitingPerson, asked.Status);
        await Factory.WithDbAsync(async db =>
        {
            var wait = await db.AgentWaits.IgnoreQueryFilters().SingleAsync(w => w.RunId == runId);
            Assert.Equal("Maria Rossi arriva tardi: chiedo a un ospite o scrivo a un indirizzo email?", AgentJson.Read<AgentQuestion>(wait.QuestionJson)!.Detail);
            Assert.True(await db.InAppNotifications.IgnoreQueryFilters().AnyAsync(n => n.EntityId == runId && n.UserId == workspace.OwnerId && n.Type == AgentNotificationTypes.Question));
        });

        // The person comes back the day after, on another server: only what is in the database is left.
        Factory.Clock.Advance(TimeSpan.FromHours(20));
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve, "Avvisa Maria Rossi e non altri");
        _provider.WillSay(new { status = "done", reason = "", summary = "Tutto chiaro con [ospite_1]", output = new { who = "[ospite_1]", nick = "[ospite_1_2]", other = "[ospite_9]" } });
        _provider.WillCall("test.order", new { who = "[ospite_1]", amount = 30 });
        _provider.WillSay(new { status = "done", reason = "", summary = "Avvisata [ospite_1]" });
        var done = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.Done, AgentReasons.GoalReached), (done.Status, done.StatusCode));
        Assert.Equal("Maria Rossi", Assert.Single(Factory.Probe.Orders, call => call.OrgId == workspace.OrgId).Input.GetProperty("who").GetString());

        var outputs = AgentJson.Read<AgentRunState>(done.StateJson)!.Outputs();
        Assert.Equal("""{"who":"Maria Rossi","nick":"maria","other":"un ospite"}""", outputs["leggi"].GetProperty("output").GetRawText());
        Assert.Equal("Avvisata Maria Rossi", outputs["avvisa"].GetProperty("summary").GetString());
        Assert.All(await StepsAsync(runId), step => Assert.DoesNotContain("[ospite", $"{step.InputJson}{step.OutputJson}{step.DetailJson}", StringComparison.Ordinal));

        var sent = _provider.Sent.ToList();
        Assert.Equal(5, sent.Count);
        Assert.All(sent, body => Assert.False(
            body.Contains("maria", StringComparison.OrdinalIgnoreCase) || body.Contains("rossi", StringComparison.OrdinalIgnoreCase) || body.Contains("@example.com", StringComparison.Ordinal), body));
        Assert.Contains("sono [ospite_1_2], arrivo tardi", sent[1], StringComparison.Ordinal);
        Assert.Contains("sono [ospite_1_2], arrivo tardi", sent[2], StringComparison.Ordinal);
        Assert.Contains("Avvisa [ospite_1] e non altri", sent[2], StringComparison.Ordinal);
        Assert.Contains("fromPreviousSteps", sent[3], StringComparison.Ordinal);
        Assert.Contains("[ospite_1]", sent[3], StringComparison.Ordinal);
    }
}
