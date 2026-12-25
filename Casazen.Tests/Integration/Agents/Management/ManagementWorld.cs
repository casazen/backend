using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>A morning of February with the whole application and its database. Only the AI is made up, and it follows the instructions by rule.</summary>
public sealed class ManagementWorld : CasazenWebApplicationFactory
{
    public static readonly DateTimeOffset Morning = new(2027, 2, 10, 9, 0, 0, TimeSpan.Zero);

    public FakeTimeProvider Clock { get; } = new(Morning);

    internal ManagementPolicyModel Model { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new[] { FeatureFlags.AgentEngine, FeatureFlags.AiTokenCredit, FeatureFlags.OwnerMonthlyStatement, FeatureFlags.OctorateConnector }.ToDictionary(flag => $"Features:{flag}", _ => (string?)"true")));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<IAgentModel>();
            services.AddSingleton<IAgentModel>(Model);
        });
    }
}

[CollectionDefinition(Name)]
public sealed class ManagementCollection : ICollectionFixture<ManagementWorld>
{
    public const string Name = "Agent management";
}

/// <summary>What the person answers. The first key found in the question, or in its code, says it; without one nobody answers.</summary>
internal sealed class PersonPlan
{
    public const string Yes = "yes";
    public const string No = "no";

    private readonly List<(string Key, Queue<string> Says)> _answers = [];

    public PersonPlan Says(string key, params string[] answers)
    {
        _answers.Add((key, new Queue<string>(answers)));
        return this;
    }

    public string? To(string code, string? detail)
    {
        foreach (var (key, says) in _answers)
        {
            if (says.Count > 0 && (code == key || detail?.Contains(key, StringComparison.OrdinalIgnoreCase) == true))
                return says.Dequeue();
        }

        return null;
    }
}

internal sealed record AskedQuestion(AgentWaitKind Kind, string Code, string? Detail, IReadOnlyDictionary<string, string> Facts, AgentQuestionInput? Input, string? Answer);

internal sealed record WorkDone(AgentRun Run, string? Summary, IReadOnlyList<AskedQuestion> Questions, IReadOnlyList<AgentStep> Steps, IReadOnlyList<string> Pages, string ReadByTheAi, string Story)
{
    public bool Asked(string code) => Questions.Any(question => question.Code == code);

    public bool Did(string tool, string? reason = null) => Steps.Any(step => step.Tool == tool && step.Outcome == AgentStepOutcome.Ok && (reason is null || step.ReasonCode == reason));

    public bool Refused(string tool, string reason) => Steps.Any(step => step.Tool == tool && step.Outcome == AgentStepOutcome.Rejected && step.ReasonCode == reason);
}

public abstract class ManagementTestBase
{
    private const int MostTurns = 60;

    protected ManagementTestBase(ManagementWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        World = world;
        World.Clock.SetUtcNow(ManagementWorld.Morning);
    }

    protected ManagementWorld World { get; }

    protected DateTime Now => World.Clock.GetUtcNow().UtcDateTime;

    protected sealed record Host(Guid OrgId, string UserId);

    protected async Task<Host> HostAsync(bool agency = false)
    {
        var (userId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(World);
        if (agency)
        {
            await InDbAsync(async db =>
            {
                (await db.Orgs.SingleAsync(org => org.Id == orgId)).PlanTier = PlanTier.Agency;
                await db.SaveChangesAsync();
            });
        }

        return new Host(orgId, userId);
    }

    protected Task InDbAsync(Func<AppDbContext, Task> work) => InScopeAsync(services => work(services.GetRequiredService<AppDbContext>()));

    protected async Task<T> FromDbAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        await using var scope = World.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    protected async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = World.Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    protected async Task<T> InOrgAsync<T>(Guid orgId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = World.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return await work(scope.ServiceProvider);
    }

    protected Task<AgentToolResult> CallAsync(
        Host host, string tool, object? input = null, bool dryRun = false, IReadOnlyList<Guid>? houses = null, string? userId = null, string? key = null) =>
        InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentToolRunner>().RunAsync(
            tool,
            new AgentToolCall(host.OrgId, userId ?? host.UserId, null, key ?? $"test:{Guid.NewGuid():N}", AgentJson.ToElement(input ?? new { }), dryRun),
            new AgentExecutionLimits(20, 40_000, null, "EUR", AgentAutonomy.WithinLimits, [tool], houses),
            CancellationToken.None));

    /// <summary>
    /// The request of a person, carried out by the specialist as its flow would: every tick has its own services, as after a restart, and the person answers what is asked.
    /// </summary>
    private protected async Task<WorkDone> AskAsync(
        Host host, string specialistKey, string request, PersonPlan? person = null, ModelFault fault = ModelFault.None, IReadOnlyList<Guid>? houses = null, string? userId = null,
        Func<string, Task>? beforeAnswer = null)
    {
        World.Model.Break(host.OrgId, fault);
        var specialist = AgentSpecialistCatalog.Find(specialistKey)!;
        var definition = new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal { Text = "La richiesta è conclusa", Checks = ["steps.completed"] },
            Steps =
            [
                new AgentFlowStep { Key = "lavoro", Kind = AgentStepKind.Agent, AgentName = "Specialista", Skills = specialist.Skills, Tools = specialist.Tools, Message = request },
            ],
            Loop = new AgentFlowLoop { Kind = "interactive", MaxAiDecisions = 20, MaxRevisions = 1, OnTransientError = AgentLoopRules.RetryOnce, OnFailure = AgentLoopRules.HandOver },
            Limits = new AgentFlowLimits { MaxSteps = 40, MaxTokens = 400_000 },
            Ask = [AgentReasons.ToolAmountOverLimit],
        };
        var asks = userId ?? host.UserId;
        var runId = await InOrgAsync(host.OrgId, async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var flow = await flows.CreateAsync(host.OrgId, asks, new AgentFlowDraft($"TEST {Guid.NewGuid():N}", definition, AgentAutonomy.WithinLimits, houses), CancellationToken.None);
            await flows.ActivateAsync(host.OrgId, asks, flow.Flow.Id, CancellationToken.None);
            var start = await services.GetRequiredService<IAgentRunStarter>().StartAsync(
                new AgentRunRequest(host.OrgId, flow.Flow.Id, new AgentSubject(AgentSubjectTypes.Organization, host.OrgId), AgentTriggerKind.Request, $"request:{Guid.NewGuid():N}"),
                CancellationToken.None);
            Assert.Equal(AgentRunStartOutcome.Started, start.Outcome);
            return start.Run!.Id;
        });

        for (var turn = 0; turn < MostTurns; turn++)
        {
            while (await TickAsync(host, runId) == AgentTickResult.Stepped)
            {
            }

            var wait = await FromDbAsync(db => db.AgentWaits.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(row => row.RunId == runId && row.ResolvedAt == null));
            if (wait is null)
            {
                var run = await RunAsync(runId);
                if (run.NextStepAt is not { } next || run.EndedAt is not null)
                    break;
                World.Clock.SetUtcNow(next);
                continue;
            }

            if (person?.To(wait.Code, DetailOf(wait)) is not { } says)
            {
                World.Clock.SetUtcNow((wait.Deadline ?? Now).AddMinutes(1));
                await InScopeAsync(services => services.GetRequiredService<AgentSweepJob>().ExecuteAsync(CancellationToken.None));
                continue;
            }

            if (beforeAnswer is not null)
                await beforeAnswer(wait.Code);
            var (option, value) = says switch
            {
                PersonPlan.Yes => (AgentAnswerOptions.Approve, (JsonElement?)null),
                PersonPlan.No => (AgentAnswerOptions.Reject, null),
                _ => (AgentAnswerOptions.Approve, AgentJson.ToElement(says)),
            };
            Assert.Equal(AgentAnswerResult.Answered, await InOrgAsync(host.OrgId, services =>
                services.GetRequiredService<IAgentQuestions>().AnswerAsync(host.OrgId, wait.Id, asks, option, value, CancellationToken.None)));
            // The next question comes after this one: the engine takes the last answer by its time.
            World.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        return await ReportAsync(host, runId);
    }

    protected Task<AgentTickResult> TickAsync(Host host, Guid runId) =>
        InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentRunEngine>().TickAsync(runId, CancellationToken.None));

    private Task<AgentRun> RunAsync(Guid runId) => FromDbAsync(db => db.AgentRuns.IgnoreQueryFilters().AsNoTracking().SingleAsync(run => run.Id == runId));

    private static string? DetailOf(AgentWait wait) => QuestionOf(wait)?.Detail;

    private static AgentQuestion? QuestionOf(AgentWait wait) => wait.QuestionJson is { } json ? AgentJson.Read<AgentQuestion>(json) : null;

    private async Task<WorkDone> ReportAsync(Host host, Guid runId)
    {
        var run = await RunAsync(runId);
        var steps = await FromDbAsync(db => db.AgentSteps.IgnoreQueryFilters().AsNoTracking().Where(step => step.RunId == runId).OrderBy(step => step.Number).ToListAsync());
        var waits = await FromDbAsync(db => db.AgentWaits.IgnoreQueryFilters().AsNoTracking()
            .Where(wait => wait.RunId == runId && (wait.Kind == AgentWaitKind.Confirmation || wait.Kind == AgentWaitKind.Reply)).OrderBy(wait => wait.CreatedAt).ToListAsync());
        var summary = steps.LastOrDefault(step => step.OutputJson is not null && step.Tool is null && step.Outcome == AgentStepOutcome.Ok)?.OutputJson is { } output
                      && JsonDocument.Parse(output).RootElement.TryGetProperty("summary", out var text)
            ? text.GetString()
            : null;
        var pages = steps.Where(step => step.EvidenceJson is not null).SelectMany(step => AgentJson.Read<List<AgentEvidence>>(step.EvidenceJson!) ?? []).Select(evidence => evidence.Reference).ToList();
        var story = string.Join('\n', steps.Select(step => $"#{step.Number} {step.Tool} {step.Outcome} {step.ReasonCode} {step.InputJson} {step.DetailJson}"))
                    + $"\n{run.Status} {run.StatusCode} decisions {run.AiDecisions}\n{string.Join('\n', waits.Select(wait => $"? {wait.Code} {wait.Option} {wait.QuestionJson}"))}";
        return new WorkDone(
            run,
            summary,
            [.. waits.Select(wait => (Wait: wait, Question: QuestionOf(wait))).Select(asked => new AskedQuestion(
                asked.Wait.Kind, asked.Wait.Code, asked.Question?.Detail, asked.Question?.Facts ?? new Dictionary<string, string>(), asked.Question?.Input, asked.Wait.Option))],
            steps,
            pages,
            World.Model.ReadIn(host.OrgId),
            story);
    }
}
