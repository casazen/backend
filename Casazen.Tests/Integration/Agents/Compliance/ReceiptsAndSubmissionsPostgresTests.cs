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

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Flow_WithAProblem_ExplainsItAsksOnceAndLooksAgainAfterTheYes(bool inOwnWords)
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        var stay = await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, 3);
        World.Model.WillFinish(host.OrgId, summary: "Una ricevuta ha una schedina in più. Guarda sul portale.", output: new { stays = new[] { stay.Id } });
        var runId = await StartAsync(host, inOwnWords);

        var asked = await RunAsync(host, runId);

        Assert.Equal(AgentRunStatus.WaitingPerson, asked.Status);
        var question = await QuestionAsync(runId);
        Assert.Contains("Da controllare: 1", question, StringComparison.Ordinal);
        var explained = inOwnWords ? "Guarda sul portale." : Output(asked, ReceiptsAndSubmissions.MatchStep).GetProperty("problems")[0].GetProperty("text").GetString()!;
        Assert.Contains(explained, question, StringComparison.Ordinal);
        Assert.Equal(inOwnWords, World.Model.Requests.Any(request => request.OrgId == host.OrgId));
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

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Flow_WithoutTheAi_StillAsksWithTheWordsOfTheRules(bool inOwnWords)
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, 3);
        World.Model.WillAnswer(host.OrgId, AgentModelReplyKind.Unavailable, configured: false);
        var runId = await StartAsync(host, inOwnWords);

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

    private Task<Guid> CreateAsync(Host host) => CreateAsync(host, ReceiptsAndSubmissions.Key);

    private Task<Guid> StartAsync(Host host, bool inOwnWords = false) => StartAsync(host, ReceiptsAndSubmissions.Key, inOwnWords);

    private async Task<string> QuestionAsync(Guid runId) => (await AskedAsync(runId)).Detail!;
}
