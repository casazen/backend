using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>A «To do» says which flow raised it: the one whose step did, inside the organization that reads.</summary>
public class AgentRunTodoPostgresTests(AgentRoutineFactory factory) : AgentRoutineTestBase(factory)
{
    [PostgresFact]
    public async Task Todo_RaisedByAStepOfARun_SaysWhichFlow()
    {
        var (workspace, flow, runId) = await RaisedInARunAsync();

        var todo = await TodoAsync(workspace);

        Assert.Equal(flow, todo.GetProperty("flowName").GetString());
        Assert.Equal(runId, (await ActivityAsync(workspace)).AgentRunId);
    }

    // The event comes from a run and a routine answers it by itself: the «To do» is the routine's, not of the flow that caused the event.
    [PostgresFact]
    public async Task Todo_RaisedByARoutineOnItsOwn_SaysNoFlow_EvenAfterTheEventOfARun()
    {
        var (workspace, _, runId) = await RaisedInARunAsync();
        await SeedRoutineAsync(workspace, "Promemoria da solo TEST");
        var other = workspace with { Booking = await Factory.SeedBookingAsync(workspace.Property, DateTime.UtcNow.AddDays(9)) };

        await RecordAsync(other, causedBy: runId);
        await DispatchAsync();

        Assert.Equal(JsonValueKind.Null, (await TodoAsync(other)).GetProperty("flowName").ValueKind);
        Assert.Null((await ActivityAsync(other)).AgentRunId);
        Assert.Single(await RunsOfAsync(workspace));
    }

    [PostgresFact]
    public async Task Todo_OfARunOfAnotherOrganization_SaysNoFlow()
    {
        var (_, _, theirRun) = await RaisedInARunAsync();
        var workspace = await SeedAsync();
        await SeedRoutineAsync(workspace);
        await RecordAsync(workspace);
        await DispatchAsync();
        await Factory.WithDbAsync(db => db.InternalActivities.IgnoreQueryFilters().Where(activity => activity.EntityId == workspace.Booking.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(activity => activity.AgentRunId, theirRun)));

        Assert.Equal(JsonValueKind.Null, (await TodoAsync(workspace)).GetProperty("flowName").ValueKind);
    }

    [PostgresFact]
    public async Task Todo_WithTheFlowsOff_SaysNoFlow()
    {
        var (workspace, _, _) = await RaisedInARunAsync();
        Factory.SwitchEngine(on: false);
        try
        {
            Assert.Equal(JsonValueKind.Null, (await TodoAsync(workspace)).GetProperty("flowName").ValueKind);
        }
        finally
        {
            Factory.SwitchEngine(on: true);
        }
    }

    private async Task<(Workspace Workspace, string Flow, Guid RunId)> RaisedInARunAsync()
    {
        var workspace = await SeedAsync();
        var flow = await ExtendAsync(workspace, await SeedRoutineAsync(workspace, $"Promemoria del flusso TEST {Guid.NewGuid():N}"));
        await RecordAsync(workspace);
        await DispatchAsync();
        var run = Assert.Single(await RunsOfAsync(workspace));
        await RunAsync(workspace, run.Id);
        return (workspace, flow.Flow.Name, run.Id);
    }

    private Task<bool> RecordAsync(Workspace workspace, Guid causedBy) => InOrgAsync(workspace.OrgId, async services =>
    {
        using (AgentRunScope.Enter(causedBy))
        {
            services.GetRequiredService<IDomainEventRecorder>().Record(
                DomainEventType.BookingModified, workspace.Booking.Id, new { bookingId = workspace.Booking.Id, propertyId = workspace.Property.Id }, orgId: workspace.OrgId);
        }

        await services.GetRequiredService<AppDbContext>().SaveChangesAsync();
        return true;
    });

    private async Task<JsonElement> TodoAsync(Workspace workspace)
    {
        using var client = Factory.CreateAuthenticatedClient(workspace.OwnerId, "PropertyOwner,PropertyManager");
        var todos = await BodyAsync(await client.GetAsync("/api/me/activities"));
        return todos.EnumerateArray().Single(todo => todo.GetProperty("activityType").GetString() == nameof(ActivityType.RoutineTask) && todo.GetProperty("entityId").GetGuid() == workspace.Booking.Id);
    }

    private Task<InternalActivity> ActivityAsync(Workspace workspace) =>
        ReadAsync(workspace, db => db.InternalActivities.AsNoTracking().SingleAsync(activity => activity.ActivityType == nameof(ActivityType.RoutineTask) && activity.EntityId == workspace.Booking.Id));
}
