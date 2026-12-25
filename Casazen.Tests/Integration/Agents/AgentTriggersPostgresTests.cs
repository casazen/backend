using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentTriggersPostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    private const string OnUpdate = """
        {
          "schema": 2,
          "goal": { "text": "Decide una persona" },
          "triggers": [{ "kind": "event", "event": "bookingModified" }],
          "steps": [{ "key": "domanda", "kind": "confirm", "message": "Procedo?" }],
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" }
        }
        """;

    [PostgresFact]
    public async Task Event_DeliveredTwice_OpensOneRun()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OnUpdate);
        var eventId = await RecordAsync(workspace, DomainEventType.BookingModified);
        await DispatchAsync();
        var run = Assert.Single(await RunsOfAsync(workspace.OrgId));
        Assert.Equal((flowId, workspace.Booking.Id, workspace.Property.Id), (run.FlowId, run.SubjectId, run.PropertyId!.Value));

        await RunAsync(workspace, run.Id);
        await AnswerAsync(workspace, run.Id, AgentAnswerOptions.Approve);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, run.Id)).Status);
        await Factory.WithDbAsync(async db =>
        {
            (await db.OutboxEvents.IgnoreQueryFilters().SingleAsync(e => e.Id == eventId)).DispatchedAt = null;
            await db.SaveChangesAsync();
        });
        await DispatchAsync();

        Assert.Equal(run.Id, Assert.Single(await RunsOfAsync(workspace.OrgId)).Id);
    }

    [PostgresFact]
    public async Task Event_WhileTheCaseIsOpen_DoesNotOpenAnother()
    {
        var workspace = await SeedAsync();
        await ActiveFlowAsync(workspace, OnUpdate);
        await RecordAsync(workspace, DomainEventType.BookingModified);
        await RecordAsync(workspace, DomainEventType.BookingModified);

        await DispatchAsync();

        Assert.Single(await RunsOfAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Event_CausedByARun_DoesNotReopenTheSameFlowButOpensTheOthers()
    {
        var workspace = await SeedAsync();
        var first = await ActiveFlowAsync(workspace, OnUpdate);
        await RecordAsync(workspace, DomainEventType.BookingModified);
        await DispatchAsync();
        var run = Assert.Single(await RunsOfAsync(workspace.OrgId));
        await RunAsync(workspace, run.Id);
        await AnswerAsync(workspace, run.Id, AgentAnswerOptions.Approve);
        await RunAsync(workspace, run.Id);

        var second = await ActiveFlowAsync(workspace, OnUpdate);
        await RecordAsync(workspace, DomainEventType.BookingModified, run.Id);
        await DispatchAsync();
        var runs = await RunsOfAsync(workspace.OrgId);
        Assert.Equal([first, second], runs.Select(r => r.FlowId));

        // The second flow answers with an event of its own: neither of the two starts again.
        await RunAsync(workspace, runs[1].Id);
        await AnswerAsync(workspace, runs[1].Id, AgentAnswerOptions.Approve);
        await RunAsync(workspace, runs[1].Id);
        await RecordAsync(workspace, DomainEventType.BookingModified, runs[1].Id);
        await DispatchAsync();
        Assert.Equal(2, (await RunsOfAsync(workspace.OrgId)).Count);
    }

    [PostgresFact]
    public async Task Event_OfAnotherOrganization_OpensNothingHere()
    {
        var here = await SeedAsync();
        var there = await SeedAsync();
        await ActiveFlowAsync(here, OnUpdate);
        await RecordAsync(there, DomainEventType.BookingModified);

        await DispatchAsync();

        Assert.Empty(await RunsOfAsync(here.OrgId));
        Assert.Empty(await RunsOfAsync(there.OrgId));
    }

    [PostgresFact]
    public async Task Event_HouseOutOfTheFlow_OpensNothing()
    {
        var workspace = await SeedAsync();
        var other = await Factory.SeedPropertyAsync(workspace.OwnerId);
        var flowId = await ActiveFlowAsync(workspace, OnUpdate);
        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().UpdateAsync(
            workspace.OrgId, workspace.OwnerId, flowId, new AgentFlowChange(PropertyIds: [other.Id]), CancellationToken.None));
        await RecordAsync(workspace, DomainEventType.BookingModified);

        await DispatchAsync();

        Assert.Empty(await RunsOfAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Schedule_AtItsHour_OpensOneRunAndPlansTheNext()
    {
        const string daily = """
            {
              "schema": 2,
              "goal": { "text": "Decide una persona" },
              "triggers": [{ "kind": "schedule", "time": "08:00" }],
              "steps": [{ "key": "domanda", "kind": "confirm", "message": "Procedo?" }],
              "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" }
            }
            """;
        var workspace = await SeedAsync();
        await ActiveFlowAsync(workspace, daily);
        var trigger = await TriggerAsync(workspace.OrgId);
        Assert.True(trigger.NextFireAt > Now);
        await SweepAsync();
        Assert.Empty(await RunsOfAsync(workspace.OrgId));

        Factory.Clock.SetUtcNow(new DateTimeOffset(trigger.NextFireAt!.Value, TimeSpan.Zero).AddMinutes(1));
        await SweepAsync();
        await SweepAsync();

        var run = Assert.Single(await RunsOfAsync(workspace.OrgId));
        Assert.Equal((AgentTriggerKind.Schedule, AgentSubjectTypes.Organization), (run.TriggerKind, run.SubjectType));
        Assert.True((await TriggerAsync(workspace.OrgId)).NextFireAt > Now);
    }

    [PostgresFact]
    public async Task Sweep_FindsARunWhoseJobWasLost()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        Factory.BackgroundJobClientMock.Invocations.Clear();

        await SweepAsync();

        Factory.BackgroundJobClientMock.Verify(
            client => client.Create(Moq.It.Is<Hangfire.Common.Job>(job => job.Type == typeof(Casazen.Infrastructure.Agents.Jobs.AgentRunJob) && job.Args.Contains(runId)), Moq.It.IsAny<Hangfire.States.IState>()),
            Moq.Times.Once());
    }

    private async Task<AgentTrigger> TriggerAsync(Guid orgId)
    {
        AgentTrigger? trigger = null;
        await Factory.WithDbAsync(async (AppDbContext db) => trigger = await db.AgentTriggers.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.OrgId == orgId && t.RevokedAt == null));
        return trigger!;
    }
}
