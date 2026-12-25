using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>The app with the memory and the suggestions on, a clock the test moves and one tool that writes for each area the tests need.</summary>
public class AgentLearningFactory : CasazenWebApplicationFactory
{
    protected virtual bool On => true;

    // At noon the day is the same in Rome and in UTC, whatever the hour the tests run.
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(RomeCalendar.StartOfDayUtc(TimeProvider.System.TodayInRomeAsDateOnly()).AddHours(12), TimeSpan.Zero));

    public SuggestionInbox Inbox { get; } = new();

    public ListeningModel Model { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentEngine}"] = "true",
            [$"Features:{FeatureFlags.AgentMemory}"] = On ? "true" : "false",
            [$"Features:{FeatureFlags.AutomationSuggestions}"] = On ? "true" : "false",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<IAgentSuggestionPublisher>();
            services.AddSingleton<IAgentSuggestionPublisher>(Inbox);
            services.RemoveAll<IAgentModel>();
            services.AddSingleton<IAgentModel>(Model);
            services.AddAgentTool<TestMessageTool>();
            services.AddAgentTool<TestSupplierTool>();
        });
    }
}

public sealed class AgentLearningOffFactory : AgentLearningFactory
{
    protected override bool On => false;
}

public sealed class SuggestionInbox : IAgentSuggestionPublisher
{
    private readonly ConcurrentQueue<(string UserId, Guid Id)> _told = new();

    public Task SuggestedAsync(Guid orgId, string userId, Guid suggestionId, CancellationToken ct)
    {
        _told.Enqueue((userId, suggestionId));
        return Task.CompletedTask;
    }

    public List<Guid> Of(string userId) => [.. _told.Where(notice => notice.UserId == userId).Select(notice => notice.Id)];
}

/// <summary>It ends every step at once and keeps what it was told.</summary>
public sealed class ListeningModel : IAgentModel
{
    public ConcurrentQueue<AgentModelRequest> Requests { get; } = new();

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        Requests.Enqueue(request);
        var answer = AgentJson.ToElement(new { status = "done", reason = "", summary = "Fatto", output = new { } });
        return Task.FromResult(new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, answer, 10, 0, true));
    }
}

public abstract class TestWriteTool(string name) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(name, 1, AgentToolEffect.ReversibleWrite, "property.write", null, """{"type":"object"}""", AgentConfirmation.Never, "Writes for a test.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct) => Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done"));
}

public sealed class TestMessageTool() : TestWriteTool("message.fortest");

public sealed class TestSupplierTool() : TestWriteTool("supplier.fortest");

public abstract class AgentLearningTestBase(AgentLearningFactory factory)
{
    protected const string Manager = "PropertyOwner,PropertyManager";

    protected AgentLearningFactory Factory { get; } = factory;

    protected DateTime Now => Factory.Clock.GetUtcNow().UtcDateTime;

    protected sealed record Workspace(Guid OrgId, string OwnerId, Property House);

    protected async Task<Workspace> SeedAsync(string houseName = "Casa Trastevere (TEST)")
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(Factory);
        return new Workspace(orgId, ownerId, await SeedHouseAsync(ownerId, houseName));
    }

    protected async Task<Property> SeedHouseAsync(string ownerId, string name)
    {
        var house = await Factory.SeedPropertyAsync(ownerId);
        await Factory.WithDbAsync(db => db.Properties.IgnoreQueryFilters().Where(property => property.Id == house.Id).ExecuteUpdateAsync(set => set.SetProperty(property => property.Name, name)));
        house.Name = name;
        return house;
    }

    protected Task<string> MemberAsync(Workspace workspace, OrgRole role = OrgRole.PropertyManager) => OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, role, ["short-rent"]);

    protected HttpClient Client(string userId) => Factory.CreateAuthenticatedClient(userId, Manager);

    protected async Task<T> InOrgAsync<T>(Guid orgId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return await work(scope.ServiceProvider);
    }

    protected Task InOrgAsync(Guid orgId, Func<IServiceProvider, Task> work) =>
        InOrgAsync(orgId, async services =>
        {
            await work(services);
            return true;
        });

    /// <summary>The services as a request of this person sees them.</summary>
    protected async Task AsPersonAsync(string userId, Func<IServiceProvider, Task> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId)], TestAuthHandler.SchemeName)),
        };
        try
        {
            await scope.ServiceProvider.GetRequiredService<IRequestTenantContext>().ResolveAsync();
            await work(scope.ServiceProvider);
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    protected Task<Guid> ActiveFlowAsync(Workspace workspace, string eventName, IReadOnlyList<Guid>? houses = null) =>
        InOrgAsync(workspace.OrgId, async services =>
        {
            var trigger = eventName == "beforeCheckin" ? new { kind = "event", @event = eventName, offsetHours = (int?)24 } : new { kind = "event", @event = eventName, offsetHours = (int?)null };
            var definition = $$"""
                {
                  "schema": 2,
                  "goal": { "text": "L'ospite ha le istruzioni", "checks": ["steps.completed"] },
                  "triggers": [{{AgentJson.Serialize(trigger)}}],
                  "steps": [{ "key": "scrivi", "kind": "agent", "agentName": "Messaggi", "message": "Scrivi all'ospite dove sono le chiavi", "tools": ["message.fortest"] }],
                  "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "stop" },
                  "ask": ["amount.over_limit"],
                  "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" }
                }
                """;
            var flows = services.GetRequiredService<IAgentFlowService>();
            var draft = new AgentFlowDraft($"Flusso {Guid.NewGuid():N}", AgentFlowDefinition.Parse(JsonDocument.Parse(definition).RootElement), AgentAutonomy.WithinLimits, houses);
            var flow = await flows.CreateAsync(workspace.OrgId, workspace.OwnerId, draft, CancellationToken.None);
            await flows.ActivateAsync(workspace.OrgId, workspace.OwnerId, flow.Flow.Id, CancellationToken.None);
            return flow.Flow.Id;
        });

    protected Task SettingsAsync(Guid orgId, bool memory = true, bool suggestions = true) =>
        InOrgAsync(orgId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            var row = await db.AgentOrgSettings.FirstOrDefaultAsync(settings => settings.OrgId == orgId);
            if (row is null)
                db.AgentOrgSettings.Add(row = new AgentOrgSettings { OrgId = orgId, UpdatedAt = Now });
            (row.MemoryEnabled, row.SuggestionsEnabled) = (memory, suggestions);
            await db.SaveChangesAsync();
        });

    protected async Task<List<AgentMemory>> MemoriesAsync(Guid orgId)
    {
        List<AgentMemory> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.AgentMemories.IgnoreQueryFilters().AsNoTracking().Where(memory => memory.OrgId == orgId).OrderBy(memory => memory.CreatedAt).ToListAsync());
        return rows;
    }

    protected async Task<List<OperatorAction>> ActionsAsync(Guid orgId)
    {
        List<OperatorAction> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.OperatorActions.IgnoreQueryFilters().AsNoTracking().Where(action => action.OrgId == orgId).OrderBy(action => action.OccurredAt).ToListAsync());
        return rows;
    }

    protected async Task<List<AutomationSuggestion>> SuggestionsAsync(Guid orgId)
    {
        List<AutomationSuggestion> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.AutomationSuggestions.IgnoreQueryFilters().AsNoTracking().Where(suggestion => suggestion.OrgId == orgId).OrderBy(suggestion => suggestion.CreatedAt).ToListAsync());
        return rows;
    }

    protected static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    protected static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode expected, string code)
    {
        var problem = await ReadAsync(response, expected);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
    }

    protected static Task<HttpResponseMessage> SayAsync(HttpClient client, string scope, string text, string? subjectType = null, Guid? subjectId = null, DateTime? expiresAt = null) =>
        client.PostAsJsonAsync("/api/agents/memory", new { scope, subjectType, subjectId, text, expiresAt });
}
