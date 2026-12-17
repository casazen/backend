using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Bookings.Services;

public sealed class BookingTimelineOperationsTests
{
    [Fact]
    public async Task Operations_RequiresPermissionsAndAttributesOnlyLinkedRequest()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        var request = await db.ServiceRequests.SingleAsync(r => r.PropertyId == world.Granted.Id);
        var stay = await db.Bookings.SingleAsync(b => b.Id == request.BookingId);
        var now = HostScopeScenario.Now.UtcDateTime;
        request.CreatedAt = now;
        request.TakenAt = now.AddHours(1);
        request.ScheduledStartUtc = now.AddHours(2);
        request.ScheduledEndUtc = now.AddHours(4);
        request.CompletedAt = now.AddHours(4);
        request.Status = ServiceRequestStatus.Completato;
        db.StayCleanings.Add(new StayCleaning
        {
            OrgId = world.OrgId,
            BookingId = stay.Id,
            PropertyId = stay.PropertyId,
            ServiceRequestId = request.Id,
            ScheduledStartUtc = now.AddDays(5),
        });
        var trigger = new OutboxEvent
        {
            OrgId = world.OrgId,
            EntityId = stay.Id,
            EventType = DomainEventType.BookingCreated,
            OccurredAt = stay.CreatedAt,
            PayloadJson = JsonSerializer.Serialize(BookingEventPayload.Of(stay, BookingEventOrigin.Host)),
        };
        db.OutboxEvents.Add(trigger);
        var routine = new Routine { OrgId = world.OrgId, Name = "Benvenuto" };
        db.Routines.Add(routine);
        db.RoutineExecutions.Add(new RoutineExecution
        {
            OrgId = world.OrgId,
            RoutineId = routine.Id,
            EventId = trigger.Id.ToString("D"),
            StartedAt = now,
            CompletedAt = now.AddMinutes(1),
            Outcome = "Success",
            ResultJson = new RoutineExecutionResult([RoutineActionResult.Done(0, RoutineActionType.MessageToGuest)], "private", 1).ToJson(),
        });
        db.RoutineExecutions.Add(new RoutineExecution
        {
            OrgId = world.OrgId,
            RoutineId = routine.Id,
            EventId = Guid.NewGuid().ToString("D"),
        });
        await db.SaveChangesAsync();
        var service = new BookingTimelineService(db);
        var basic = await service.GetAsync(stay.Id, false, includeOperations: true);
        Assert.NotNull(basic);
        Assert.DoesNotContain(basic, e => e.Data.ServiceRequestId.HasValue || e.Data.RoutineId.HasValue);
        var events = await service.GetAsync(stay.Id, false, includeOperations: true, includeServices: true, includeRoutines: true);
        Assert.NotNull(events);
        var workflow = Assert.Single(events, e => e.Kind == BookingTimelineKind.RoutineExecution);
        Assert.Equal("MessageToGuest", Assert.Single(workflow.Data.RoutineActions!).Type);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(workflow.Data));
        var serviceEvents = events.Where(e => e.Data.ServiceRequestId.HasValue).ToList();
        Assert.Collection(serviceEvents,
            sent =>
            {
                Assert.Equal(BookingTimelineKind.ServiceRequested, sent.Kind);
                Assert.Equal("Routine", sent.Data.Actor);
                Assert.Equal(request.ScheduledStartUtc, sent.Data.ScheduledStartUtc);
                Assert.Equal(request.ScheduledEndUtc, sent.Data.ScheduledEndUtc);
            },
            taken =>
            {
                Assert.Equal(BookingTimelineKind.ServiceAccepted, taken.Kind);
                Assert.Equal("Supplier", taken.Data.Actor);
                Assert.Equal(request.TakenAt, taken.At);
            },
            completed =>
            {
                Assert.Equal(BookingTimelineKind.ServiceCompleted, completed.Kind);
                Assert.Equal(request.CompletedAt, completed.At);
            });
        Assert.All(serviceEvents, e => Assert.Equal(request.Id, e.Data.ServiceRequestId));
        Assert.DoesNotContain(events, e => e.Kind == BookingTimelineKind.PropertyReady);
    }

    [Fact]
    public async Task PropertyReady_RequiresRecordedReadinessAndTimestamp()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        var checkout = await db.StayCheckouts.FirstAsync(c => c.OrgId == world.OrgId);
        var service = new BookingTimelineService(db);
        checkout.PropertyReady = true;
        await db.SaveChangesAsync();
        Assert.DoesNotContain((await service.GetAsync(checkout.BookingId, false, includeOperations: true))!,
            e => e.Kind == BookingTimelineKind.PropertyReady);
        checkout.PropertyReadyAt = HostScopeScenario.Now.UtcDateTime;
        await db.SaveChangesAsync();
        var events = await service.GetAsync(checkout.BookingId, false, includeOperations: true);
        var ready = Assert.Single(events!, e => e.Kind == BookingTimelineKind.PropertyReady);
        Assert.Equal(checkout.PropertyReadyAt, ready.At);
        Assert.Null(ready.Data.Actor);
    }
}
