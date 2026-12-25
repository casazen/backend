using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Compliance;

/// <summary>The ready flow as a host switches it on: its scripts in the isolated process, its evening, its question.</summary>
[Collection(ComplianceCollection.Name)]
public class ReceiptsAndSubmissionsPostgresTests(ComplianceWorld world) : ComplianceTestBase(world)
{
    [PostgresFact]
    public async Task Flow_WhenEverythingAddsUp_FilesTheReceiptAndAsksNothing()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        await StayAsync(house, 0, 2, Sent.ByHand);
        Receipt(house, 2, 2);

        var run = await RunAsync(host, await StartAsync(host));

        Assert.Equal((AgentRunStatus.Done, 0), (run.Status, run.TokensUsed));
        Assert.Equal(1, await ProofsAsync(host));
        Assert.DoesNotContain(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck));
        Assert.DoesNotContain(World.Model.Requests, request => request.OrgId == host.OrgId);
        Assert.Equal(1, World.Portal.Logins(house.User));
        Assert.Equal(1, Output(run, ReceiptsAndSubmissions.DownloadStep).GetProperty("receipts").GetProperty("downloaded").GetInt32());
    }

    [PostgresFact]
    public async Task Flow_WithAProblem_ExplainsItAsksOnceAndLooksAgainAfterTheYes()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        var stay = await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, 3);
        World.Model.WillFinish(host.OrgId, summary: "Una ricevuta ha una schedina in più. Guarda sul portale.", output: new { stays = new[] { stay.Id } });
        var runId = await StartAsync(host);

        var asked = await RunAsync(host, runId);

        Assert.Equal(AgentRunStatus.WaitingPerson, asked.Status);
        var question = await QuestionAsync(runId);
        Assert.Contains("Da controllare: 1", question, StringComparison.Ordinal);
        Assert.Contains("Guarda sul portale.", question, StringComparison.Ordinal);
        Assert.Equal(host.OwnerId, Assert.Single(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck)).StaffUserId);
        Assert.All(World.Model.Requests.Where(request => request.OrgId == host.OrgId), request =>
        {
            var said = JsonSerializer.Serialize(request);
            Assert.DoesNotContain("Verdi", said, StringComparison.Ordinal);
            Assert.DoesNotContain("workspace-", said, StringComparison.Ordinal);
        });

        await StayAsync(house, 2, 1, Sent.ByHand);
        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(host, runId, AgentAnswerOptions.Approve));
        var done = await RunAsync(host, runId);

        Assert.Equal(AgentRunStatus.Done, done.Status);
        Assert.Equal(0, Output(done, ReceiptsAndSubmissions.AgainStep).GetProperty("problemsTotal").GetInt32());
        Assert.Equal(1, await ProofsAsync(host));
        Assert.DoesNotContain(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck));
    }

    [PostgresFact]
    public async Task Flow_WithoutTheAi_StillAsksWithTheWordsOfTheRules()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, 3);
        World.Model.WillAnswer(host.OrgId, AgentModelReplyKind.Unavailable, configured: false);
        var runId = await StartAsync(host);

        var asked = await RunAsync(host, runId);

        Assert.Equal(AgentRunStatus.WaitingPerson, asked.Status);
        Assert.Contains("Da controllare: 1", await QuestionAsync(runId), StringComparison.Ordinal);
        await AnswerAsync(host, runId, AgentAnswerOptions.Reject);
        var left = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Cancelled, AgentReasons.ConfirmRejected), (left.Status, left.StatusCode));
        Assert.Single(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck));
    }

    [PostgresFact]
    public async Task Flow_WithAPortalThatDoesNotAnswer_StillComparesWhatThereIs()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 3, 2, Sent.ByHand);
        World.Portal.Silent[house.User] = true;
        World.Model.WillFinish(host.OrgId);
        var runId = await StartAsync(host);

        var run = await RunAsync(host, runId);
        for (var minute = 0; run.Status == AgentRunStatus.Running && minute < 10; minute++)
        {
            World.Clock.Advance(TimeSpan.FromMinutes(2));
            run = await RunAsync(host, runId);
        }

        Assert.Equal(AgentRunStatus.WaitingPerson, run.Status);
        Assert.InRange(World.Portal.Logins(house.User), 2, 6);
        Assert.Contains(await TodosAsync(host), t => t.EntityType == InternalActivity.BookingEntityType && t.StaffUserId == host.OwnerId);
    }

    [PostgresFact]
    public async Task Flow_WithTheDownloadOff_SaysItAndGoesOn()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 0, 2, Sent.ByHand);
        var runId = await StartAsync(host);
        var configuration = Factory.Services.GetRequiredService<IConfiguration>();
        configuration[$"Features:{FeatureFlags.HostTaskAutomation}"] = "false";
        try
        {
            var run = await RunAsync(host, runId);

            Assert.Equal(AgentRunStatus.Done, run.Status);
            Assert.False(Output(run, ReceiptsAndSubmissions.DownloadStep).GetProperty("receipts").GetProperty("available").GetBoolean());
            Assert.Equal(0, World.Portal.Logins(house.User));
        }
        finally
        {
            configuration[$"Features:{FeatureFlags.HostTaskAutomation}"] = "true";
        }
    }

    [PostgresFact]
    public async Task Flow_AQuestionNobodyAnsweredDoesNotTakeThePlaceOfTheNextEvening()
    {
        var host = await HostAsync();
        World.Clock.SetUtcNow(ComplianceWorld.Evening.AddMinutes(-5));
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, 3);
        World.Model.WillFinish(host.OrgId);
        World.Model.WillFinish(host.OrgId);
        await CreateAsync(host);

        World.Clock.SetUtcNow(ComplianceWorld.Evening);
        await SweepAsync();
        var first = Assert.Single(await RunsOfAsync(host.OrgId));
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(host, first.Id)).Status);

        World.Clock.SetUtcNow(ComplianceWorld.Evening.AddDays(1).AddMinutes(-10));
        await SweepAsync();
        await RunAsync(host, first.Id);
        World.Clock.SetUtcNow(ComplianceWorld.Evening.AddDays(1));
        await SweepAsync();

        var runs = await RunsOfAsync(host.OrgId);
        Assert.Equal(2, runs.Count);
        Assert.Equal(AgentRunStatus.Done, runs[0].Status);
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(host, runs[1].Id)).Status);
        Assert.Single(await TodosAsync(host), t => t.ActivityType == nameof(ActivityType.ReceiptToCheck));
    }

    [PostgresFact]
    public async Task Flow_CanBeTriedWithoutTouchingAnything()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        var flowId = await CreateAsync(host);

        var trial = await InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentTrialService>().TryAsync(host.OrgId, host.OwnerId, flowId, null, CancellationToken.None));

        Assert.All(trial.Cases, tried => Assert.NotEqual(AgentTrialOutcome.Fail, tried.Outcome));
        Assert.Equal(0, World.Portal.Logins(house.User));
        Assert.Empty(await TodosAsync(host));
    }

    private Task<Guid> CreateAsync(Host host) => InOrgAsync(host.OrgId, async services =>
    {
        var templates = services.GetRequiredService<IAgentFlowTemplates>();
        var flows = services.GetRequiredService<IAgentFlowService>();
        var draft = new AgentFlowDraft(
            "Ricevute", templates.DefinitionOf(ReceiptsAndSubmissions.Key, "it", null)!, AgentAutonomy.WithinLimits, Author: AgentVersionAuthor.Builder,
            Scripts: templates.ScriptsOf(ReceiptsAndSubmissions.Key, "it"));
        var flow = await flows.CreateAsync(host.OrgId, host.OwnerId, draft, CancellationToken.None);
        await flows.ActivateAsync(host.OrgId, host.OwnerId, flow.Flow.Id, CancellationToken.None);
        return flow.Flow.Id;
    });

    private async Task<Guid> StartAsync(Host host)
    {
        var flowId = await CreateAsync(host);
        var start = await InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentRunStarter>().StartAsync(
            new AgentRunRequest(host.OrgId, flowId, new AgentSubject(AgentSubjectTypes.Organization, host.OrgId), AgentTriggerKind.Request, $"request:{Guid.NewGuid():N}"),
            CancellationToken.None));
        Assert.Equal(AgentRunStartOutcome.Started, start.Outcome);
        return start.Run!.Id;
    }

    private async Task<AgentRun> RunAsync(Host host, Guid runId)
    {
        for (var tick = 0; tick < 40; tick++)
        {
            var result = await InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentRunEngine>().TickAsync(runId, CancellationToken.None));
            if (result != AgentTickResult.Stepped)
                break;
        }

        return await FindRunAsync(runId);
    }

    private Task<AgentAnswerResult> AnswerAsync(Host host, Guid runId, string option) => InOrgAsync(host.OrgId, async services =>
    {
        var wait = await services.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>().AgentWaits.AsNoTracking().SingleAsync(w => w.RunId == runId && w.ResolvedAt == null);
        return await services.GetRequiredService<IAgentQuestions>().AnswerAsync(host.OrgId, wait.Id, host.OwnerId, option, null, CancellationToken.None);
    });

    private async Task<string> QuestionAsync(Guid runId)
    {
        string? question = null;
        await Factory.WithDbAsync(async db => question = await db.AgentWaits.IgnoreQueryFilters().Where(w => w.RunId == runId && w.ResolvedAt == null).Select(w => w.QuestionJson).SingleAsync());
        return Json(question!).GetProperty("detail").GetString()!;
    }

    private static JsonElement Output(AgentRun run, string step) => Json(run.StateJson!).GetProperty("steps").GetProperty(step).GetProperty("output");
}
