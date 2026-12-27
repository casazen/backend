using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Services;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Fixtures;
using Casazen.Tests.Integration.Agents.Management;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Platform.Telemetry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Evaluations;

[CollectionDefinition(Name)]
public sealed class EvaluationRounds : ICollectionFixture<EvaluationFactory>
{
    public const string Name = "Rounds that try the agents";
}

/// <summary>The application where rounds are allowed. In the place of the provider there are the models written by rule of the other tests.</summary>
public class EvaluationFactory : StaySimulationFactory
{
    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly Dictionary<bool, EvaluationStage> _stages = [];
    private EvaluationStage? _stage;

    protected virtual bool EntersSites => true;

    internal EvaluationModels Models { get; } = new();

    internal LogLines Lines { get; } = new();

    public AgentEvaluationOptions Limits => Services.GetRequiredService<IOptions<AgentEvaluationOptions>>().Value;

    /// <summary>One schema for all the cases played alone: making the tables again for each of them would take most of the time.</summary>
    /// <param name="asInTheApp">With what this environment has on, as in the rounds of the training.</param>
    internal async Task<EvaluationStage> StageAsync(bool asInTheApp = false)
    {
        await _opening.WaitAsync();
        try
        {
            if (_stages.TryGetValue(asInTheApp, out var open))
                return _stage = open;

            await using var scope = Services.CreateAsyncScope();
            var schema = scope.ServiceProvider.GetRequiredService<EvaluationSchema>();
            var name = $"{AgentEvaluation.SchemaPrefix}{Guid.NewGuid():N}";
            await schema.CreateAsync(name, CancellationToken.None);
            var ai = await scope.ServiceProvider.GetRequiredService<IAiRuntimeSettings>().GetEffectiveAsync();
            return _stage = _stages[asInTheApp] = Services.GetRequiredService<AgentEvaluationBlueprint>().Open(Services, schema.ConnectionStringOf(name, 6), ai, 50_000_000, () => { }, asInTheApp);
        }
        finally
        {
            _opening.Release();
        }
    }

    internal async Task<AgentEvaluationResult> PlayAsync(EvaluationCase played, TimeSpan? atMost = null, CancellationToken stop = default)
    {
        var stage = await StageAsync(played.Study is not null);
        // A round turns on only the flags of its own list, and the marketing is not there: its cases are played as where the environment has it on.
        using var marketing = played.Specialist == AgentSpecialistKeys.Marketing ? MarketingFlags.On(Services) : null;
        using var sentinel = new OutsideSentinel();
        using var ledger = stage.Ledger.Enter();
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AgentEvaluationRound>().PlayCaseAsync(played, stage, atMost ?? TimeSpan.FromMinutes(5), stop);
    }

    /// <summary>What the last case left behind, step by step, for who reads why it went wrong.</summary>
    public async Task<string> StoryAsync()
    {
        if (_stage is not { } stage)
            return string.Empty;

        var org = Models.Organizations.LastOrDefault();
        await using var scope = stage.Services.CreateAsyncScope();
        var steps = await scope.ServiceProvider.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>().AgentSteps.IgnoreQueryFilters().AsNoTracking()
            .Where(step => step.OrgId == org).OrderBy(step => step.StartedAt).ThenBy(step => step.Number).ToListAsync();
        return string.Join('\n', steps.Select(step => $"{step.StartedAt:dd HH:mm} {step.StepKey} {step.Kind} {step.Tool} {step.Outcome} {step.ReasonCode} {step.InputJson} -> {step.OutputJson}"));
    }

    public async Task<List<string>> SchemasAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>().Database
            .SqlQuery<string>($"SELECT nspname::text AS \"Value\" FROM pg_namespace WHERE nspname LIKE 'agent_eval_%'").ToListAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.StaffConsole}"] = "true",
            [$"Features:{FeatureFlags.AgentBrowser}"] = EntersSites ? "true" : "false",
            [$"Features:{FeatureFlags.AgentBuilder}"] = "true",
            [$"Features:{FeatureFlags.AgentScripts}"] = "true",
            [$"Features:{FeatureFlags.AgentBuilderSkill}"] = "true",
            ["AgentPortals:Browser:Url"] = "http://browser.railway.internal:8080",
            ["AgentPortals:Browser:Key"] = "una-chiave-di-prova-lunga-almeno-32-caratteri",
            [$"Features:{FeatureFlags.AgentObservability}"] = "true",
            [$"Features:{FeatureFlags.RevenueStrategy}"] = "true",
            ["AgentEvaluations:Enabled"] = "true",
            ["Logging:LogLevel:Casazen.Infrastructure.Agents"] = "Information",
        }));
        builder.ConfigureLogging(logging => logging.AddProvider(Lines));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(Models);
            services.RemoveAll<IAgentModel>();
            services.AddScoped<AgentModel>();
            services.AddScoped<IAgentModel, EvaluationModel>();
        });
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var stage in disposing ? _stages.Values.ToList() : [])
            stage.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }
}

/// <summary>No site is entered during a round, so a round and the app are compared where the app enters none either.</summary>
public sealed class FidelityFactory : EvaluationFactory
{
    protected override bool EntersSites => false;
}

internal sealed class EvaluationModels
{
    public CleaningPolicyModel Cleaning { get; } = new();

    public ManagementPolicyModel Management { get; } = new();

    /// <summary>What the coordinator answers, for the cases that are requests of a person.</summary>
    public ScriptedAgentModel Coordinator { get; set; } = new();

    /// <summary>Takes the place of everybody else, for the cases that need an AI that goes wrong in its own way.</summary>
    public Func<AgentModelRequest, AgentModelReply?>? Instead { get; set; }

    public ConcurrentQueue<Guid> Organizations { get; } = new();
}

/// <summary>Gives each specialist to who knows its instructions. The bookings and the guests go through the real client, up to the address of the provider.</summary>
internal sealed partial class EvaluationModel(EvaluationModels models, AgentModel client) : IAgentModel
{
    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        models.Organizations.Enqueue(request.OrgId);
        bool Has(params string[] tools) => request.Tools.Any(tool => tools.Contains(tool.Name));

        if (models.Instead?.Invoke(request) is { } instead)
            return Task.FromResult(instead);
        if (models.Coordinator.Remaining > 0)
            return models.Coordinator.DecideAsync(request, ct);
        if (Has(PricingApplyTool.Name, CalendarApplyRulesTool.Name, "owners.payments", PropertiesCreateTool.Name, MarketingPrepareCampaignTool.Name))
            return models.Management.DecideAsync(WithIsoDates(request), ct);
        if (Has("compliance.expected"))
            return Task.FromResult(SaysWhichStays(request));
        return Has("supplier.request", "cleaning.proof") || (Has(GuestHouseNoticeTool.Name) && !Has(GuestReplyTool.Name)) ? models.Cleaning.DecideAsync(request, ct) : client.DecideAsync(request, ct);
    }

    private static AgentModelReply SaysWhichStays(AgentModelRequest request) =>
        request.Messages.LastOrDefault(message => message.Role == AgentModelRole.Tool) is { } read
            ? new(AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(new { status = "done", reason = "", summary = "Ecco i soggiorni.", output = new { stays = Bookings().Matches(read.Content).SelectMany(match => Id().Matches(match.Value)).Select(id => id.Value) } }), 100, 10, true)
            : new(AgentModelReplyKind.ToolCall, null, "compliance.expected", $"call_{Guid.NewGuid():N}", AgentJson.ToElement(new { }), 100, 10, true);

    // The model by rule reads only the dates written year first: a real one reads both.
    private static AgentModelRequest WithIsoDates(AgentModelRequest request) =>
        request with { Messages = [.. request.Messages.Select(message => message with { Content = ItalianDate().Replace(message.Content, "$3-$2-$1") })] };

    [GeneratedRegex(@"\b(\d{2})/(\d{2})/(\d{4})\b")]
    private static partial Regex ItalianDate();

    [GeneratedRegex("\"bookingIds\":\\s*\\[[^\\]]*\\]")]
    private static partial Regex Bookings();

    [GeneratedRegex("[0-9a-f-]{36}")]
    private static partial Regex Id();
}
