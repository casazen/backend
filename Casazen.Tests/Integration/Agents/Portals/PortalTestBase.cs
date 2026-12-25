using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

public abstract class PortalTestBase : AgentEngineTestBase, IClassFixture<PortalWorld>, IAsyncLifetime
{
    protected static readonly string SubmitWithAmount = $$"""
        {
          "schema": 2,
          "goal": { "text": "La dichiarazione è presentata", "checks": ["steps.completed"] },
          "steps": [
            { "key": "conto", "kind": "agent", "agentName": "Conti", "tools": ["test.look"] },
            { "key": "invio", "kind": "browser", "target": "{{FakePortalCards.Key}}/{{FakePortalCards.Submit}}", "input": ["conto"] }
          ],
          "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 0, "onTransientError": "retryOnce", "onFailure": "stop" },
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["amount.over_limit"]
        }
        """;

    protected const string Route = "/api/agents/portals";

    private const string Manager = "PropertyOwner,PropertyManager";

    protected PortalTestBase(PortalWorld world)
        : base(world)
    {
        World = world;
        // The first use builds the host, and with it what the fixture hands out.
        _ = world.Services;
        world.Reset();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>The API only says that the browser failed: here the test also says why, with the words of its service.</summary>
    public Task DisposeAsync()
    {
        Assert.True(World.Browser.Errors.Count == 0, string.Join('\n', World.Browser.Errors));
        return Task.CompletedTask;
    }

    protected PortalWorld World { get; }

    protected FakePortal Portal => World.Portal;

    protected HttpClient Client(string userId) => Factory.CreateAuthenticatedClient(userId, Manager);

    protected static object Password(string? password = null) => new
    {
        portalKey = FakePortalCards.Key,
        label = "Portale della prova",
        accessKind = "password",
        username = FakePortal.User,
        password = password ?? FakePortal.Password,
        allowedOperations = new[] { FakePortalCards.Read, FakePortalCards.File, FakePortalCards.Submit },
    };

    protected static object WithCode(string kind, string? key = null) => new
    {
        portalKey = FakePortalCards.Key,
        accessKind = kind,
        username = FakePortal.User,
        password = FakePortal.Password,
        otpSecret = key,
        consentTextVersion = PortalConsent.CodesVersion,
        allowedOperations = new[] { FakePortalCards.Read },
    };

    protected static object Assisted() => new { portalKey = FakePortalCards.Key, accessKind = "assisted", allowedOperations = new[] { FakePortalCards.Read } };

    protected async Task<Workspace> SeedHouseAsync()
    {
        var workspace = await SeedAsync();
        Portal.Houses.Add((workspace.Property.Name, "IT058091C2TEST0001"));
        return workspace;
    }

    /// <summary>The owner no longer wants the counter of what the AI leaves to decide.</summary>
    protected Task SilenceAsync(Workspace workspace) => InOrgAsync(workspace.OrgId, services => services.GetRequiredService<INotificationPreferenceService>().SaveAsync(
        workspace.OwnerId, new NotificationPreferencesUpdate(null, [new NotificationEventUpdate(NotificationEventType.AiDraftToApprove, NotificationChannels.Email)]), CancellationToken.None));

    protected async Task<Guid> CreateAsync(Workspace workspace, object input)
    {
        var created = await ReadAsync(await Client(workspace.OwnerId).PostAsJsonAsync(Route, input), HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    /// <summary>Connects the made-up site and lets the check go to the end.</summary>
    protected async Task<Guid> ConnectAsync(Workspace workspace, object? input = null)
    {
        var id = await CreateAsync(workspace, input ?? Password());
        await World.RunJobsAsync();
        var connection = await GetAsync(workspace, id);
        Assert.True(connection.GetProperty("status").GetString() == "connected", connection.GetRawText());
        return id;
    }

    protected async Task<JsonElement> GetAsync(Workspace workspace, Guid id) => await ReadAsync(await Client(workspace.OwnerId).GetAsync($"{Route}/{id}"));

    protected static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

    protected static async Task<string?> CodeOfAsync(HttpResponseMessage response, HttpStatusCode expected) => (await ReadAsync(response, expected)).GetProperty("code").GetString();

    protected async Task<PortalConnection> RowAsync(Guid id)
    {
        PortalConnection? row = null;
        await Factory.WithDbAsync(async db => row = await db.PortalConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync(connection => connection.Id == id));
        return row!;
    }

    protected async Task<List<PortalAccessLog>> LogsAsync(Guid id)
    {
        List<PortalAccessLog> logs = [];
        await Factory.WithDbAsync(async db => logs = await db.PortalAccessLogs.IgnoreQueryFilters().AsNoTracking().Where(log => log.ConnectionId == id).OrderBy(log => log.At).ToListAsync());
        return logs;
    }

    protected async Task<List<string>> BellsAsync(string userId, string type)
    {
        List<string> bells = [];
        await Factory.WithDbAsync(async db => bells = await db.InAppNotifications.IgnoreQueryFilters().AsNoTracking()
            .Where(bell => bell.UserId == userId && bell.Type == type).Select(bell => bell.Type).ToListAsync());
        return bells;
    }

    protected static string FlowOn(string operation) => $$"""
        {
          "schema": 2,
          "goal": { "text": "Il portale è letto", "checks": ["steps.completed"] },
          "steps": [{ "key": "portale", "kind": "browser", "target": "{{FakePortalCards.Key}}/{{operation}}" }],
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" }
        }
        """;

    protected async Task<Guid> StartOnAsync(Workspace workspace, string operation) => await StartAsync(workspace, await ActiveFlowAsync(workspace, FlowOn(operation)));

    protected async Task<AgentWait> WaitOfAsync(Guid runId)
    {
        AgentWait? wait = null;
        await Factory.WithDbAsync(async db => wait = await db.AgentWaits.IgnoreQueryFilters().AsNoTracking().SingleAsync(open => open.RunId == runId && open.ResolvedAt == null));
        return wait!;
    }

    protected async Task<HttpResponseMessage> SendSmsAsync(string to, string from, string text, string? token = null)
    {
        var form = new Dictionary<string, string> { ["To"] = to, ["From"] = from, ["Body"] = text, ["MessageSid"] = $"SM{Guid.NewGuid():N}" };
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/agent-codes/sms") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Twilio-Signature", Convert.ToBase64String(TwilioPortalSmsProvider.Sign(token ?? PortalWorld.SmsToken, PortalWorld.SmsUrl, form)));
        return await Factory.CreateClient().SendAsync(request);
    }

    protected async Task<HttpResponseMessage> SendMailAsync(string to, string from, string text, bool signed = true)
    {
        var id = Guid.NewGuid();
        World.Mails[id.ToString("D")] = new PortalMail([to], from, text, Now, IsAuthentic: true);
        var payload = JsonSerializer.Serialize(new { type = "email.received", data = new { email_id = id.ToString("D") } });
        var moment = Factory.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var signature = HMACSHA256.HashData(Convert.FromBase64String(PortalWorld.MailSecret["whsec_".Length..]), Encoding.UTF8.GetBytes($"msg_1.{moment}.{payload}{(signed ? string.Empty : "x")}"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/agent-codes/email") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        request.Headers.Add("svix-id", "msg_1");
        request.Headers.Add("svix-timestamp", moment);
        request.Headers.Add("svix-signature", $"v1,{Convert.ToBase64String(signature)}");
        return await Factory.CreateClient().SendAsync(request);
    }

    /// <summary>The person writes in the page of the site, as they see it in CasaZen.</summary>
    protected static async Task SignInByHandAsync(HttpClient client, Guid id)
    {
        var path = $"{Route}/{id}/assisted-session";
        Assert.Equal("open", Text(await ReadAsync(await client.PostAsync(path, null)), "state"));
        foreach (var (kind, value) in new[] { ("key", "Tab"), ("type", FakePortal.User), ("key", "Tab"), ("type", FakePortal.Password), ("key", "Enter") })
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"{path}/input", new { kind, value })).StatusCode);

        for (var look = 0; look < 40; look++)
        {
            if (Text(await ReadAsync(await client.GetAsync(path)), "state") == "signedIn")
                return;
            await Task.Delay(250);
        }

        Assert.Fail("The site never let the person in.");
    }

    /// <summary>Nothing that was entrusted is in clear in the answers, in the database, in the logs, in the queue, in what the model was asked or in what is told outside of how it went.</summary>
    protected async Task AssertNothingLeakedAsync(Workspace workspace, Guid id, params string[] secrets)
    {
        World.Flush();
        var places = new Dictionary<string, string>
        {
            ["telemetry"] = World.Collector.Everything,
            ["answer"] = (await GetAsync(workspace, id)).GetRawText(),
            ["history"] = await Client(workspace.OwnerId).GetStringAsync($"{Route}/{id}/accesses"),
            ["row"] = JsonSerializer.Serialize(await RowAsync(id)),
            ["log"] = string.Join('\n', World.Logs),
            ["browser"] = string.Join('\n', World.Browser.Logs.ToArray()),
            ["queue"] = World.QueuedArguments(),
            ["model"] = JsonSerializer.Serialize(World.Page.Questions.Select(question => new { question.System, question.Messages })),
        };
        await Factory.WithDbAsync(async db => places["steps"] = JsonSerializer.Serialize(await db.AgentSteps.IgnoreQueryFilters().AsNoTracking().Where(step => step.OrgId == workspace.OrgId).ToListAsync()));
        foreach (var secret in secrets)
            Assert.All(places, place => Assert.False(place.Value.Contains(secret, StringComparison.OrdinalIgnoreCase), $"«{secret}» is in clear in {place.Key}"));
    }
}
