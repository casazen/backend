using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Tests.Integration.ServiceRequests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Observability;

public sealed class AgentObservabilityFactory : AgentEngineFactory
{
    internal InterventionNotificationRecorder Notifications { get; } = new();

    public HttpClient Staff() => CreateAuthenticatedClient("auth0|platform-admin", "Admin");

    public Task WithoutAsync(string flag, Func<Task> work) => WithFlagAsync(flag, "false", work);

    public Task WithAsync(string flag, Func<Task> work) => WithFlagAsync(flag, "true", work);

    private async Task WithFlagAsync(string flag, string value, Func<Task> work)
    {
        var configuration = Services.GetRequiredService<IConfiguration>();
        var before = configuration[$"Features:{flag}"];
        configuration[$"Features:{flag}"] = value;
        try
        {
            await work();
        }
        finally
        {
            configuration[$"Features:{flag}"] = before;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.StaffConsole}"] = "true",
            [$"Features:{FeatureFlags.AgentObservability}"] = "true",
            ["AgentObservability:TraceUrlTemplate"] = "https://grafana.example/trace/{traceId}",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPushNotificationService>();
            services.AddSingleton<IPushNotificationService>(Notifications);
        });
    }
}

/// <summary>The counts are of the whole platform, so every test begins far enough from the ones before: no window of the page or of an alert reaches them.</summary>
public abstract class AgentObservabilityTestBase : AgentEngineTestBase, IClassFixture<AgentObservabilityFactory>, IAsyncLifetime
{
    protected AgentObservabilityTestBase(AgentObservabilityFactory factory)
        : base(factory)
    {
        Observed = factory;
        factory.Clock.Advance(TimeSpan.FromDays(200));
    }

    protected AgentObservabilityFactory Observed { get; }

    // A run left open is still there after any time: the next test would find it stuck.
    public Task InitializeAsync() => Factory.WithDbAsync(db => db.AgentRuns.IgnoreQueryFilters().Where(run => run.EndedAt == null)
        .ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, AgentRunStatus.Cancelled).SetProperty(run => run.EndedAt, run => run.StartedAt)));

    public Task DisposeAsync() => Task.CompletedTask;

    protected async Task LookAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentMonitorJob>().ExecuteAsync(CancellationToken.None);
    }

    protected async Task<AgentRun> AddRunAsync(Workspace workspace, Guid flowId, Action<AgentRun> about)
    {
        AgentRun? added = null;
        await Factory.WithDbAsync(async db =>
        {
            var version = await db.AgentFlowVersions.IgnoreQueryFilters().AsNoTracking().OrderByDescending(v => v.Number).FirstAsync(v => v.FlowId == flowId);
            var run = new AgentRun
            {
                OrgId = workspace.OrgId,
                FlowId = flowId,
                FlowVersionId = version.Id,
                FlowVersionNumber = version.Number,
                SubjectType = "booking",
                SubjectId = Guid.NewGuid(),
                TriggerKind = AgentTriggerKind.Request,
                TriggerKey = $"request:{Guid.NewGuid():N}",
                OwnerUserId = workspace.OwnerId,
                Status = AgentRunStatus.Done,
                StartedAt = Now.AddMinutes(-20),
                EndedAt = Now.AddMinutes(-10),
                Deadline = Now.AddDays(1),
                Specialist = "bookings",
            };
            about(run);
            db.AgentRuns.Add(run);
            await db.SaveChangesAsync();
            added = run;
        });
        return added!;
    }

    protected Task AddCallsAsync(Guid orgId, int count, Action<AgentCall>? about = null) => Factory.WithDbAsync(async db =>
    {
        for (var i = 0; i < count; i++)
        {
            var call = new AgentCall
            {
                OrgId = orgId,
                Kind = AgentCallKind.Model,
                Provider = "deepseek",
                Model = "simulated",
                Outcome = AgentStepOutcome.Ok,
                Tokens = 100,
                DurationMs = 100 * (i + 1),
                At = Now.AddMinutes(-1),
            };
            about?.Invoke(call);
            db.AgentCalls.Add(call);
        }

        await db.SaveChangesAsync();
    });

    protected Task<AgentToolExecution> AddWriteAsync(Workspace workspace, Guid? runId, string tool, AgentStepOutcome? outcome = AgentStepOutcome.Ok, DateTime? at = null) =>
        InOrgAsync(workspace.OrgId, async services =>
        {
            var db = services.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>();
            var write = new AgentToolExecution
            {
                OrgId = workspace.OrgId,
                Key = $"test:{Guid.NewGuid():N}",
                RunId = runId,
                UserId = workspace.OwnerId,
                Tool = tool,
                ToolVersion = 1,
                InputHash = new string('0', AgentToolExecution.HashLength),
                Outcome = outcome,
                StartedAt = at ?? Now.AddMinutes(-1),
            };
            db.AgentToolExecutions.Add(write);
            await db.SaveChangesAsync();
            return write;
        });
}
