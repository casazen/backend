using System.Globalization;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.GuestPortal;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Users.Services;
using Microsoft.EntityFrameworkCore;
using Kind = Casazen.Core.Services.BookingTimelineKind;

namespace Casazen.Infrastructure.Services;

public sealed partial class BookingTimelineService
{
    private static readonly JsonSerializerOptions EventJson = new(JsonSerializerDefaults.Web);

    private async Task<BookingTimelineFacts> WithOperationsAsync(
        BookingTimelineFacts facts, Booking stay, bool services, bool routines, bool agreedTimes, bool includeAmounts, CancellationToken ct)
    {
        var operations = new List<BookingTimelineEvent>();
        var actors = new Dictionary<Kind, BookingTimelineActor>();
        var org = stay.OrgId;
        var id = stay.Id;
        var ready = await db.StayCheckouts.AsNoTracking()
            .Where(c => c.OrgId == org && c.BookingId == id && c.PropertyReady == true)
            .Select(c => c.PropertyReadyAt).FirstOrDefaultAsync(ct);
        if (ready.HasValue)
            operations.Add(Entry(Kind.PropertyReady, ready.Value, new()));

        var changes = await db.GuestStayChanges.AsNoTracking()
            .Where(c => c.OrgId == org && c.BookingId == id)
            .Select(c => new { c.CreatedAt, c.ApprovedAt, c.RejectedAt, c.OriginalArrival, c.OriginalDeparture, c.OriginalGuests, c.OriginalChildren, c.Arrival, c.Departure, c.Adults, c.ChildrenAges }).ToListAsync(ct);
        foreach (var change in changes)
        {
            operations.Add(Entry(Kind.GuestChangeRequested, change.CreatedAt, new()
            {
                Actor = "Guest",
                Change = Change(
                    DateOnly.FromDateTime(change.OriginalArrival), DateOnly.FromDateTime(change.Arrival),
                    DateOnly.FromDateTime(change.OriginalDeparture), DateOnly.FromDateTime(change.Departure),
                    change.OriginalGuests, change.Adults + change.ChildrenAges.Length),
            }));
            if (change.ApprovedAt is { } approved)
                operations.Add(Entry(Kind.GuestChangeAccepted, approved, new() { Actor = "Host" }));
            if (change.RejectedAt is { } rejected)
                operations.Add(Entry(Kind.GuestChangeDeclined, rejected, new() { Actor = "Host" }));
        }

        var charges = new List<GuestHostExtraOrder>();
        var extras = await db.GuestHostExtraOrders.AsNoTracking()
            .Where(c => c.OrgId == org && c.BookingId == id)
            .ToListAsync(ct);
        var payments = facts.Payments.ToList();
        foreach (var extra in extras)
        {
            if (extra is { PaidAt: { } paidAt, IsPaidWithBooking: false } && extra.Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled)
            {
                payments.Add(new BookingTimelinePayment(PaymentStatus.Completed, extra.CollectedWith ?? PaymentMethod.CreditCard, extra.Amount, extra.PaidAt!.Value)
                {
                    ServiceName = extra.Name,
                    ThroughStripe = extra.CollectedWith is null,
                    WithPaymentLink = extra.IsHostCharge && extra.CollectedWith is null,
                });
            }
            if (extra.IsHostCharge)
            {
                if (extra.Status != GuestHostExtraStatus.Cancelled)
                    charges.Add(extra);
                continue;
            }
            var confirmed = agreedTimes && extra.Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled;
            operations.Add(Entry(Kind.GuestExtraRequested, extra.CreatedAt, new()
            {
                Actor = "Guest",
                ServiceName = extra.Name,
                Amount = includeAmounts ? extra.Amount : null,
                ExtraStatus = extra.Status.ToString(),
                AgreedTime = confirmed ? extra.AgreedTime?.ToString("HH:mm", CultureInfo.InvariantCulture) : null,
                AgreedCalendar = confirmed ? extra.AgreedCalendar?.ToString() : null,
            }));
        }

        var requestIds = services ? await AddServicesAsync(stay, operations, ct) : [];
        // RoutineEventHandler keys executions by the outbox row, not the booking id.
        // Include child entities only through their own organisation and stay.
        var outbox = await db.OutboxEvents.AsNoTracking()
            .Where(e => e.OrgId == org && (e.EntityId == id ||
                (routines && (requestIds.Contains(e.EntityId) ||
                    db.Payments.Any(p => p.OrgId == org && p.BookingId == id && p.Id == e.EntityId) ||
                    db.GuestCheckInSessions.Any(s => s.OrgId == org && s.BookingId == id && s.Id == e.EntityId) ||
                    db.AlloggiatiWebReports.Any(a => a.OrgId == org && a.BookingId == id && a.Id == e.EntityId)))))
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id)
            .Select(e => new { e.Id, e.EventType, e.EntityId, e.OccurredAt, e.PayloadJson, e.ActorUserId }).ToListAsync(ct);
        var requesters = requestIds.Length == 0
            ? []
            : await db.OutboxEvents.AsNoTracking()
                .Where(e => e.OrgId == org && requestIds.Contains(e.EntityId) && e.EventType == DomainEventType.ServiceRequestCreated && e.ActorUserId != null)
                .Select(e => new { e.EntityId, e.ActorUserId }).ToListAsync(ct);
        var names = await UserShortNames.OfAsync(
            db, outbox.Select(e => e.ActorUserId).Concat(requesters.Select(e => e.ActorUserId)).Concat(charges.Select(c => c.AddedByUserId)), ct);
        string? NameOf(string? userId) => userId is null ? null : names.GetValueOrDefault(userId);
        foreach (var charge in charges)
            operations.Add(Entry(Kind.ChargeAdded, charge.CreatedAt, new()
            {
                Actor = nameof(BookingEventOrigin.Host),
                ActorName = NameOf(charge.AddedByUserId),
                ServiceName = charge.Name,
                Amount = includeAmounts ? charge.Amount : null,
            }));
        operations = operations.Select(o => o.Kind == Kind.ServiceRequested && o.Data.Actor == nameof(ServiceRequestActorParty.Host)
            && requesters.FirstOrDefault(q => q.EntityId == o.Data.ServiceRequestId) is { } requester
                ? o with { Data = o.Data with { ActorName = NameOf(requester.ActorUserId) } }
                : o).ToList();
        var noShow = outbox.FirstOrDefault(e => e.EntityId == id && e.EventType == DomainEventType.BookingNoShowMarked);
        foreach (var e in outbox.Where(e => e.EntityId == id))
        {
            Kind? kind = e.EventType switch
            {
                DomainEventType.BookingCreated => Kind.Created,
                DomainEventType.BookingModified => Kind.BookingModified,
                DomainEventType.BookingConfirmed => Kind.Confirmed,
                DomainEventType.BookingCancelled => Kind.Cancelled,
                DomainEventType.BookingNoShowMarked => Kind.NoShowMarked,
                DomainEventType.CheckInCompleted => Kind.Arrived,
                DomainEventType.CheckOutCompleted => Kind.CheckedOut,
                DomainEventType.PropertyReadyDeclared => Kind.PropertyReady,
                _ => null,
            };
            if (kind is null) continue;
            var payload = PayloadOf(e.PayloadJson, stay);
            var origin = payload?.Origin.ToString();
            var name = payload?.Origin == BookingEventOrigin.Host ? NameOf(e.ActorUserId) : null;
            if (kind is Kind.BookingModified or Kind.NoShowMarked ||
                (kind == Kind.Arrived && origin == "System" && noShow is not null && e.OccurredAt <= noShow.OccurredAt))
                operations.Add(Entry(kind.Value, e.OccurredAt, new()
                {
                    Actor = origin,
                    ActorName = name,
                    Change = payload?.Changes is { } was
                        ? Change(was.CheckInWas ?? payload.CheckIn, payload.CheckIn, was.CheckOutWas ?? payload.CheckOut, payload.CheckOut,
                            was.GuestsWere, was.GuestsNow, was.PropertyWas is not null)
                        : null,
                }));
            else if (origin is not null)
            {
                actors[kind.Value] = new(origin, name);
                if (kind == Kind.Created) actors[Kind.RequestReceived] = new(origin, name);
            }
        }
        if (noShow is null && stay.NoShowAt is { } marked)
            operations.Add(Entry(Kind.NoShowMarked, marked, new()));

        if (routines && outbox.Count > 0)
        {
            var keys = outbox.Select(e => e.Id.ToString("D")).ToArray();
            var runs = await db.RoutineExecutions.AsNoTracking()
                .Where(e => e.OrgId == org && keys.Contains(e.EventId) && e.Routine!.OrgId == org)
                .OrderBy(e => e.StartedAt).ThenBy(e => e.Id)
                .Select(e => new { e.RoutineId, e.Routine!.Name, e.Outcome, e.StartedAt, e.CompletedAt, e.ResultJson })
                .ToListAsync(ct);
            foreach (var run in runs)
            {
                var actions = RoutineExecutionResult.Parse(run.ResultJson).Actions
                    .Where(a => a is not null).Select(a => new BookingTimelineAction(a.Type.ToString(), a.Outcome)).ToList();
                operations.Add(new BookingTimelineEvent(Kind.RoutineExecution, run.CompletedAt ?? run.StartedAt,
                    run.CompletedAt.HasValue ? BookingTimelineState.Done : BookingTimelineState.Current,
                    new() { Actor = "Routine", RoutineId = run.RoutineId, RoutineName = run.Name, RoutineOutcome = run.Outcome, RoutineActions = actions }));
            }
        }
        return facts with { Payments = payments, Operations = operations, Actors = actors };
    }

    private static BookingTimelineChange Change(
        DateOnly checkInWas, DateOnly checkIn, DateOnly checkOutWas, DateOnly checkOut, int? guestsWere, int? guests, bool propertyChanged = false)
    {
        var guestsChanged = guestsWere != guests;
        return new(
            checkInWas != checkIn ? checkInWas : null, checkInWas != checkIn ? checkIn : null,
            checkOutWas != checkOut ? checkOutWas : null, checkOutWas != checkOut ? checkOut : null,
            guestsChanged ? guestsWere : null, guestsChanged ? guests : null, propertyChanged);
    }

    private static BookingEventPayload? PayloadOf(string json, Booking stay)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<BookingEventPayload>(json, EventJson);
            return payload?.BookingId == stay.Id && payload.PropertyId == stay.PropertyId && Enum.IsDefined(payload.Origin)
                ? payload : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static BookingTimelineEvent Entry(Kind kind, DateTime at, BookingTimelineData data) =>
        new(kind, at, BookingTimelineState.Done, data);

    private async Task<Guid[]> AddServicesAsync(Booking stay, List<BookingTimelineEvent> operations, CancellationToken ct)
    {
        var cleaning = await db.StayCleanings.AsNoTracking()
            .Where(c => c.OrgId == stay.OrgId && c.PropertyId == stay.PropertyId && c.BookingId == stay.Id)
            .Select(c => new { c.ServiceRequestId, c.InternalActivityId, c.CreatedAt, c.ScheduledStartUtc })
            .FirstOrDefaultAsync(ct);
        if (cleaning?.InternalActivityId is not null && cleaning.ServiceRequestId is null)
            operations.Add(Entry(Kind.CleaningScheduled, cleaning.CreatedAt, new()
            {
                Actor = "Routine",
                ServiceCategory = "cleaning",
                ScheduledStartUtc = cleaning.ScheduledStartUtc,
            }));

        // These are two-party rows. Follow the host reader's visibility rules even for a known stay.
        var requests = await db.ServiceRequests.AsNoTracking().IgnoreQueryFilters()
            .Where(r => r.OrgId == stay.OrgId && r.BookingId == stay.Id && r.PropertyId == stay.PropertyId
                && r.RentalContext == ServiceRequestRentalContext.ShortRent)
            .OnlyVisibleToHost()
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new
            {
                r.Id,
                r.ServiceNameSnapshot,
                r.Category,
                Supplier = r.SupplierOrg.Name,
                r.Status,
                r.CreatedAt,
                r.UpdatedAt,
                r.TakenAt,
                r.CompletedAt,
                r.PaidAt,
                r.StartedAt,
                r.CancelledAt,
                r.CancelledBy,
                r.PaidBy,
                r.AutoAccepted,
                r.QuoteEventsJson,
                r.QuoteSentAt,
                r.ProposedAt,
                r.ProposedStartUtc,
                r.ProposedEndUtc,
                r.ScheduledStartUtc,
                r.ScheduledEndUtc,
            }).ToListAsync(ct);

        foreach (var request in requests)
        {
            var data = new BookingTimelineData
            {
                ServiceRequestId = request.Id,
                ServiceCategory = request.Category,
                ServiceName = request.ServiceNameSnapshot,
                SupplierName = request.Supplier,
            };
            var quotes = ServiceRequestJson.ReadQuoteEvents(request.QuoteEventsJson);
            var history = ServiceRequestHistory.Build(new ServiceRequestMilestones(
                request.Status, request.CreatedAt, request.UpdatedAt, request.TakenAt, request.CompletedAt,
                request.PaidAt, null, request.StartedAt, request.CancelledAt, CancelledBy: request.CancelledBy,
                PaidBy: request.PaidBy, AutoAccepted: request.AutoAccepted, QuoteEvents: quotes), null);
            foreach (var step in history)
            {
                var kind = step.Event switch
                {
                    ServiceRequestHistoryEvents.QuoteSent => Kind.ServiceQuoted,
                    ServiceRequestHistoryEvents.QuoteWithdrawn => Kind.ServiceQuoteWithdrawn,
                    ServiceRequestHistoryEvents.QuoteRejected => Kind.ServiceQuoteRejected,
                    _ => step.Status switch
                    {
                        ServiceRequestStatus.Richiesto => Kind.ServiceRequested,
                        ServiceRequestStatus.PresoInCarico => Kind.ServiceAccepted,
                        ServiceRequestStatus.InCorso => Kind.ServiceStarted,
                        ServiceRequestStatus.Completato => Kind.ServiceCompleted,
                        ServiceRequestStatus.Pagato => Kind.ServicePaid,
                        ServiceRequestStatus.Rifiutato => Kind.ServiceDeclined,
                        ServiceRequestStatus.Annullato => Kind.ServiceCancelled,
                        _ => throw new InvalidOperationException("Unexpected service history status."),
                    },
                };
                var actor = kind == Kind.ServiceRequested && request.Id == cleaning?.ServiceRequestId
                    ? "Routine" : step.Actor.ToString();
                operations.Add(Entry(kind, step.At, data with
                {
                    Actor = actor,
                    ScheduledStartUtc = kind is Kind.ServiceRequested or Kind.ServiceAccepted ? request.ScheduledStartUtc : null,
                    ScheduledEndUtc = kind is Kind.ServiceRequested or Kind.ServiceAccepted ? request.ScheduledEndUtc : null,
                }));
            }
            if (request.ProposedAt is { } proposed)
                operations.Add(Entry(Kind.ServiceProposed, proposed, data with
                {
                    Actor = "Supplier",
                    ScheduledStartUtc = request.ProposedStartUtc,
                    ScheduledEndUtc = request.ProposedEndUtc,
                }));
            if (request.QuoteSentAt is { } sent && !history.Any(h => h.Event == ServiceRequestHistoryEvents.QuoteSent))
                operations.Add(Entry(Kind.ServiceQuoted, sent, data with { Actor = "Supplier" }));
        }
        return requests.Select(r => r.Id).ToArray();
    }
}
