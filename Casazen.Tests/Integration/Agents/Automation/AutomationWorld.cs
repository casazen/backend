using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Updates;
using Casazen.Infrastructure.Http;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Automation;

/// <summary>The API with scripts, webhooks and updates on. The code runs in the real isolated process; only the service that receives the webhooks is made up.</summary>
public sealed class AutomationWorld : AgentEngineFactory
{
    private readonly ConcurrentQueue<Job> _jobs = new();

    public WebhookReceiver Receiver { get; } = new();

    public ReleaseShelf Shelf { get; } = new();

    public NoticeLog Notices { get; } = new();

    public AdaptingModel Adapting => Services.GetRequiredService<AdaptingModel>();

    /// <summary>The queue refuses every new job, as when its database does not answer.</summary>
    public bool QueueIsDown { get; set; }

    /// <summary>Runs with the flag off, then puts it back.</summary>
    public async Task WithoutAsync(string flag, Func<Task> work)
    {
        var configuration = Services.GetRequiredService<IConfiguration>();
        configuration[$"Features:{flag}"] = "false";
        try
        {
            await work();
        }
        finally
        {
            configuration[$"Features:{flag}"] = "true";
        }
    }

    public IReadOnlyList<Job> JobsOf<T>() => [.. _jobs.Where(job => job.Type == typeof(T))];

    public async Task RunAsync(Job job)
    {
        await using var scope = Services.CreateAsyncScope();
        var arguments = job.Args.Select(argument => argument is CancellationToken ? CancellationToken.None : argument).ToArray();
        await (Task)job.Method.Invoke(ActivatorUtilities.GetServiceOrCreateInstance(scope.ServiceProvider, job.Type), arguments)!;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentScripts}"] = "true",
            [$"Features:{FeatureFlags.AgentWebhooks}"] = "true",
            [$"Features:{FeatureFlags.AgentFlowUpdates}"] = "true",
            ["App:ApiBaseUrl"] = "https://api.example.com/",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAgentWebhookSender>();
            services.AddSingleton<IAgentWebhookSender>(Receiver);
            services.RemoveAll<IAgentNoticePublisher>();
            services.AddSingleton<IAgentNoticePublisher>(Notices);

            Shelf.GoBack();
            services.AddSingleton(Shelf);
            services.RemoveAll<IAgentToolCatalog>();
            services.AddScoped<AgentToolCatalog>();
            services.AddScoped<IAgentToolCatalog, ShelfCatalog>();
            services.AddAgentTool<NoteV1>().AddAgentTool<NoteV2>().AddAgentTool<BookV1>().AddAgentTool<BookV2>().AddAgentTool<PowerV1>().AddAgentTool<PowerV2>();
            services.AddAgentTool<LetterTool>().AddAgentTool<MessageTool>().AddAgentTool<ReadingTool>();
            services.AddAgentFlowTransformation(new AgentFunctionRename(LetterTool.Name, 1, MessageTool.Name, 1));
            services.AddAgentTexts(new ReleaseTexts());

            services.RemoveAll<IAgentModel>();
            services.AddSingleton(new AdaptingModel(Model));
            services.AddSingleton<IAgentModel>(provider => provider.GetRequiredService<AdaptingModel>());
            BackgroundJobClientMock
                .Setup(client => client.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Returns<Job, IState>((job, _) =>
                {
                    if (QueueIsDown)
                        throw new BackgroundJobClientException("The queue does not answer.", new TimeoutException());
                    _jobs.Enqueue(job);
                    return Guid.NewGuid().ToString("N");
                });
        });
    }
}

[CollectionDefinition(Name)]
public sealed class AutomationCollection : ICollectionFixture<AutomationWorld>
{
    public const string Name = "Agent automation";
}

public sealed class WebhookReceiver : IAgentWebhookSender
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<AgentWebhookAnswer>> _answers = new();

    private readonly ConcurrentQueue<AgentWebhookMessage> _messages = new();

    public void WillAnswer(string host, params AgentWebhookAnswer[] answers)
    {
        foreach (var answer in answers)
            _answers.GetOrAdd(host, _ => new()).Enqueue(answer);
    }

    public IReadOnlyList<AgentWebhookMessage> MessagesTo(string host) => [.. _messages.Where(message => new Uri(message.Url).Host == host)];

    public Task<AgentWebhookAnswer> SendAsync(AgentWebhookMessage message, CancellationToken ct)
    {
        _messages.Enqueue(message);
        return Task.FromResult(_answers.TryGetValue(new Uri(message.Url).Host, out var answers) && answers.TryDequeue(out var answer) ? answer : new AgentWebhookAnswer(AgentWebhookOutcome.Delivered, 200));
    }
}

public abstract class AutomationTestBase(AutomationWorld world) : AgentEngineTestBase(world)
{
    protected const string Manager = "PropertyOwner,PropertyManager";

    protected AutomationWorld World { get; } = world;

    protected HttpClient Client(string userId) => Factory.CreateAuthenticatedClient(userId, Manager);

    protected Task<Guid> ScriptedFlowAsync(Workspace workspace, string definition, AgentAutonomy autonomy, params AgentScriptDraft[] scripts) =>
        InOrgAsync(workspace.OrgId, async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var draft = new AgentFlowDraft($"Flusso {Guid.NewGuid():N}", AgentFlowDefinition.Parse(Json(definition)), autonomy, Author: AgentVersionAuthor.Builder, Scripts: scripts);
            var flow = await flows.CreateAsync(workspace.OrgId, workspace.OwnerId, draft, CancellationToken.None);
            await flows.ActivateAsync(workspace.OrgId, workspace.OwnerId, flow.Flow.Id, CancellationToken.None);
            return flow.Flow.Id;
        });

    protected static string NewHost() => $"lavanderia-{Guid.NewGuid():N}.example.com";

    protected static HttpRequestMessage Signed(string url, string secret, string body, string id, long timestamp)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url).AbsolutePath) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(WebhookSignature.IdHeader, id);
        request.Headers.Add(WebhookSignature.TimestampHeader, $"{timestamp}");
        request.Headers.Add(WebhookSignature.SignatureHeader, WebhookSignature.Sign(secret, id, timestamp, bytes));
        return request;
    }

    protected static JsonElement OutputOf(string? stateJson, string step) => Json(stateJson!).GetProperty("steps").GetProperty(step).GetProperty("output");
}
