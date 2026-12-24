using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class ServiceRequestEventsAndRescheduleTests
{
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private static async Task<List<OutboxEvent>> EventsAsync(ServiceRequestScenario scenario) =>
        await scenario.Db.OutboxEvents.AsNoTracking().OrderBy(e => e.EventType).ThenBy(e => e.Id).ToListAsync();

    // Value by value, not a substring of the JSON: the payload's ids are random GUIDs, and one of them can hold the digits of an amount.
    private static IEnumerable<string> JsonValuesOf(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().SelectMany(property => JsonValuesOf(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(JsonValuesOf),
        JsonValueKind.String => [element.GetString()!],
        _ => [element.GetRawText()],
    };

    [Fact]
    public async Task Create_RecordsServiceRequestCreated_OnceWithIdsOnly()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync(recordEvents: true);

        var request = await scenario.RequestAsync();

        var recorded = Assert.Single(await EventsAsync(scenario));
        Assert.Equal((DomainEventType.ServiceRequestCreated, scenario.HostOrgId, request.Id), (recorded.EventType, recorded.OrgId, recorded.EntityId));
        Assert.Equal($"service-request-created:{request.Id:N}", recorded.DedupKey);
        var payload = JsonSerializer.Deserialize<ServiceRequestEventPayload>(recorded.PayloadJson, ReadOptions)!;
        Assert.Equal(
            (request.Id, scenario.BookingId, scenario.PropertyId, scenario.SupplierOrgId, ServiceCategories.Cleaning, ServiceRequestRentalContext.ShortRent, ServiceRequestStatus.Richiesto),
            (payload.ServiceRequestId, payload.BookingId, payload.PropertyId, payload.SupplierOrgId, payload.Category, payload.RentalContext, payload.Status));
        Assert.DoesNotContain(ServiceRequestScenario.HostNotes, recorded.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain(ServiceRequestScenario.PropertyAddress, recorded.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain(ServiceRequestScenario.ServicePriceCents.ToString(System.Globalization.CultureInfo.InvariantCulture), recorded.PayloadJson, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(recorded.PayloadJson);
        Assert.Contains(document.RootElement.EnumerateObject(), m => string.Equals(m.Name, "bookingId", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Complete_RecordsServiceRequestCompleted_OnceForTheRequest()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync(recordEvents: true);
        var taken = await scenario.TakenAsync();

        var completed = await scenario.CompleteAfterWorkAsync(taken.Id, scenario.SupplierOrgId, new CompleteServiceRequestCommand(FinalAmountCents: 6500));

        var events = await EventsAsync(scenario);
        Assert.Equal([DomainEventType.ServiceRequestCreated, DomainEventType.ServiceRequestCompleted, DomainEventType.ServiceRequestAgreed], events.Select(e => e.EventType));
        var done = events[1];
        Assert.Equal((completed.Id, scenario.HostOrgId, $"service-request-completed:{completed.Id:N}"), (done.EntityId, done.OrgId, done.DedupKey));
        var payload = JsonSerializer.Deserialize<ServiceRequestEventPayload>(done.PayloadJson, ReadOptions)!;
        Assert.Equal((ServiceRequestStatus.Completato, scenario.BookingId), (payload.Status, payload.BookingId));
        using var recorded = JsonDocument.Parse(done.PayloadJson);
        Assert.DoesNotContain("6500", JsonValuesOf(recorded.RootElement));
    }

    [Fact]
    public async Task Reject_RecordsTheAnswerOfTheSupplier_WithoutItsReason()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync(recordEvents: true);
        var request = await scenario.RequestAsync();

        await scenario.Service.RejectAsync(request.Id, scenario.SupplierOrgId, "Sono in ferie");

        var declined = Assert.Single(await EventsAsync(scenario), e => e.EventType == DomainEventType.ServiceRequestDeclined);
        Assert.Equal((request.Id, scenario.HostOrgId), (declined.EntityId, declined.OrgId));
        var payload = JsonSerializer.Deserialize<ServiceRequestEventPayload>(declined.PayloadJson, ReadOptions)!;
        Assert.Equal((ServiceRequestStatus.Rifiutato, scenario.BookingId), (payload.Status, payload.BookingId));
        Assert.DoesNotContain("ferie", declined.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutARecorder_NothingIsRecorded()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var taken = await scenario.TakenAsync();

        await scenario.CompleteAfterWorkAsync(taken.Id, scenario.SupplierOrgId);

        Assert.Empty(await EventsAsync(scenario));
    }

    private static CreateServiceRequestCommand Command(ServiceRequestScenario scenario, int? agreed) =>
        new(
            scenario.HostOrgId,
            ServiceRequestScenario.HostUserId,
            scenario.PropertyId,
            scenario.BookingId,
            scenario.SupplierOrgId,
            ServiceCategories.Cleaning,
            ServiceRequestUrgency.Normal,
            "Note",
            ChargeToGuest: false,
            ServiceRequestRentalContext.ShortRent,
            ServiceListingId: null,
            ScheduledStartUtc: ServiceRequestScenario.FridayAt10,
            DurationMinutes: 120,
            AgreedAmountCents: agreed);

    [Fact]
    public async Task AgreedAmount_IsTheEstimatedAmountOfTheRequest()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();

        var agreed = await scenario.Service.CreateAsync(Command(scenario, 5000));
        var none = await scenario.Service.CreateAsync(Command(scenario, null) with { ScheduledStartUtc = ServiceRequestScenario.SaturdayAt09 });

        Assert.Equal(5000, agreed.EstimatedAmountCents);
        Assert.Null(none.EstimatedAmountCents);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ServiceRequestLimits.MaxAmountCents + 1)]
    public async Task AgreedAmount_OutsideTheBoundsOfARequest_IsRefusedBeforeAnythingIsSaved(int agreed)
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => scenario.Service.CreateAsync(Command(scenario, agreed)));

        Assert.Equal(ServiceRequestErrorCodes.AmountInvalid, error.Code);
        Assert.Empty(scenario.Db.ServiceRequests);
    }

    [Fact]
    public async Task OutsideStay_SupplierCannotProposeADayAfterCheckout()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var request = await scenario.RequestAsync();
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => scenario.Service.ProposeTimeAsync(
            request.Id, scenario.SupplierOrgId, ServiceRequestScenario.SupplierUserId,
            new ProposeServiceRequestTimeCommand(ServiceRequestScenario.FridayAt10.AddDays(7))));
        Assert.Equal(ServiceRequestErrorCodes.OutsideStay, error.Code);
        Assert.Null((await scenario.ReadAsync(request.Id)).ProposedStartUtc);
    }

    [Theory]
    [InlineData(7, 21, 60)] // Starts before arrival (Europe/Rome, UTC+2).
    [InlineData(12, 21, 61)] // Ends a minute after midnight on the day following departure.
    [InlineData(13, 7, 240)] // Excursion on the day after departure.
    public async Task OutsideStay_RequiresAnUnlinkedRequest(int day, int hour, int duration)
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var command = Command(scenario, null) with
        {
            ScheduledStartUtc = new DateTime(2026, 10, day, hour, 0, 0, DateTimeKind.Utc),
            DurationMinutes = duration,
        };
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => scenario.Service.CreateAsync(command));
        Assert.Equal(ServiceRequestErrorCodes.OutsideStay, error.Code);
        Assert.Empty(scenario.Db.ServiceRequests);
        var independent = await scenario.Service.CreateAsync(command with { BookingId = null });
        Assert.Null(independent.BookingId);
    }

    [Fact]
    public async Task OnDepartureDay_ExclusiveMidnightEndIsAllowed_ButMovingPastTheStayIsRefused()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var start = new DateTime(2026, 10, 12, 20, 0, 0, DateTimeKind.Utc);
        var request = await scenario.Service.CreateAsync(Command(scenario, null) with { ScheduledStartUtc = start });
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => scenario.Service.RescheduleAsHostAsync(
            request.Id, scenario.HostOrgId, start.AddDays(1), start.AddDays(1).AddHours(2)));
        Assert.Equal(ServiceRequestErrorCodes.OutsideStay, error.Code);
        Assert.Equal(start, (await scenario.ReadAsync(request.Id)).ScheduledStartUtc);
    }

    [Fact]
    public async Task Reschedule_MovesANewRequestToAnotherTime()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var request = await scenario.RequestAsync();
        var start = ServiceRequestScenario.SaturdayAt09;

        var moved = await scenario.Service.RescheduleAsHostAsync(request.Id, scenario.HostOrgId, start, start.AddMinutes(90));

        Assert.Equal((start, start.AddMinutes(90), ServiceRequestStatus.Richiesto), (moved.ScheduledStartUtc, moved.ScheduledEndUtc, moved.Status));
        var stored = await scenario.ReadAsync(request.Id);
        Assert.Equal((start, start.AddMinutes(90), request.ServiceListingId, request.EstimatedAmountCents), (stored.ScheduledStartUtc, stored.ScheduledEndUtc, stored.ServiceListingId, stored.EstimatedAmountCents));
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("proposed")]
    [InlineData("quote")]
    [InlineData("group")]
    [InlineData("completed")]
    public async Task Reschedule_RefusesARequestThatIsNotSimplyWaiting(string state)
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var request = await scenario.RequestAsync();
        await scenario.ChangeRequestAsync(request.Id, r =>
        {
            switch (state)
            {
                case "taken":
                    r.Status = ServiceRequestStatus.PresoInCarico;
                    break;
                case "completed":
                    r.Status = ServiceRequestStatus.Completato;
                    break;
                case "proposed":
                    r.ProposedStartUtc = ServiceRequestScenario.FridayAt14;
                    r.ProposedEndUtc = ServiceRequestScenario.FridayAt14.AddHours(2);
                    r.ProposedAt = ServiceRequestScenario.Instant.UtcDateTime;
                    break;
                case "quote":
                    r.QuoteSentAt = ServiceRequestScenario.Instant.UtcDateTime;
                    r.QuoteLinesJson = """[{"label":"Pulizia","amountCents":8000}]""";
                    r.QuoteTotalCents = 8000;
                    break;
                default:
                    r.GroupId = Guid.NewGuid();
                    r.GroupRole = ServiceRequestGroupRole.Primary;
                    break;
            }
        });
        var before = await scenario.ReadAsync(request.Id);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => scenario.Service.RescheduleAsHostAsync(
            request.Id, scenario.HostOrgId, ServiceRequestScenario.SaturdayAt09, ServiceRequestScenario.SaturdayAt09.AddHours(2)));

        Assert.Equal(ServiceRequestErrorCodes.InvalidTransition, error.Code);
        Assert.Equal(ServiceRequestErrorCodes.CannotRescheduleMessageKey, error.MessageKey);
        Assert.Equal(before.ScheduledStartUtc, (await scenario.ReadAsync(request.Id)).ScheduledStartUtc);
    }

    [Fact]
    public async Task Reschedule_OfAnotherOrgsRequest_IsNotFound()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var request = await scenario.RequestAsync();

        var error = await Assert.ThrowsAsync<NotFoundException>(() => scenario.Service.RescheduleAsHostAsync(
            request.Id, scenario.SupplierOrgId, ServiceRequestScenario.SaturdayAt09, ServiceRequestScenario.SaturdayAt09.AddHours(2)));

        Assert.Equal(ServiceRequestErrorCodes.NotFound, error.Code);
        Assert.Equal(request.ScheduledStartUtc, (await scenario.ReadAsync(request.Id)).ScheduledStartUtc);
    }

    [Fact]
    public async Task Reschedule_ChecksTheNewTime()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var request = await scenario.RequestAsync();
        await scenario.SeedAsync(ServiceRequestStatus.PresoInCarico, r =>
        {
            r.BookingId = null;
            r.ScheduledStartUtc = ServiceRequestScenario.SaturdayAt09.AddMinutes(30);
            r.ScheduledEndUtc = ServiceRequestScenario.SaturdayAt09.AddHours(2);
        });
        var start = ServiceRequestScenario.SaturdayAt09;

        var busy = await Assert.ThrowsAsync<DomainConflictException>(
            () => scenario.Service.RescheduleAsHostAsync(request.Id, scenario.HostOrgId, start, start.AddHours(2)));
        var backwards = await Assert.ThrowsAsync<DomainRuleException>(
            () => scenario.Service.RescheduleAsHostAsync(request.Id, scenario.HostOrgId, start, start.AddHours(-1)));
        var seconds = await Assert.ThrowsAsync<DomainRuleException>(
            () => scenario.Service.RescheduleAsHostAsync(request.Id, scenario.HostOrgId, start, start.AddSeconds(90)));

        Assert.Equal(ServiceRequestErrorCodes.CommitmentConflict, busy.Code);
        Assert.Equal(ServiceRequestErrorCodes.TimeInvalid, backwards.Code);
        Assert.Equal(ServiceRequestErrorCodes.TimeInvalid, seconds.Code);
        Assert.Equal(request.ScheduledStartUtc, (await scenario.ReadAsync(request.Id)).ScheduledStartUtc);
    }
}
