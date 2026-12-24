using Casazen.Core.Entities.Enums;

namespace Casazen.Infrastructure.Events;

/// <summary>
/// Which routines a domain event starts (NF-21, ADR-022): the <see cref="DomainEventType"/> of the outbox to the
/// <see cref="RoutineEventType"/> of the routine engine. A time trigger is resolved from the kind of its payload. Every other type
/// (<c>ServiceRequestCreated</c>, the Octorate events, the types later epics add) starts no routine.
/// </summary>
/// <remarks>
/// The arrival of the guests, registered by the host or automatically, is <see cref="DomainEventType.CheckInCompleted"/>: it starts the
/// routines the host configures on "Check-in effettuato" (<see cref="RoutineEventType.CheckinOccurred"/>), not the ones on the online check-in.
/// </remarks>
public static class RoutineEventMap
{
    private static readonly IReadOnlyDictionary<DomainEventType, RoutineEventType> DomainEvents =
        new Dictionary<DomainEventType, RoutineEventType>
        {
            [DomainEventType.BookingCreated] = RoutineEventType.BookingNew,
            [DomainEventType.BookingConfirmed] = RoutineEventType.BookingConfirmed,
            [DomainEventType.BookingModified] = RoutineEventType.BookingModified,
            [DomainEventType.BookingCancelled] = RoutineEventType.BookingCanceled,
            [DomainEventType.CheckInCompleted] = RoutineEventType.CheckinOccurred,
            [DomainEventType.CheckOutCompleted] = RoutineEventType.CheckoutOccurred,
            [DomainEventType.IdVerificationCompleted] = RoutineEventType.IdVerificationCompleted,
            [DomainEventType.AlloggiatiReceiptArrived] = RoutineEventType.AlloggiatiReceiptArrived,
            [DomainEventType.ServiceRequestCompleted] = RoutineEventType.ActivityCompleted,
            [DomainEventType.PaymentSucceeded] = RoutineEventType.PaymentSucceeded,
            [DomainEventType.PaymentFailed] = RoutineEventType.PaymentFailed,
            [DomainEventType.GuestMessageReceived] = RoutineEventType.GuestMessageReceived,
            [DomainEventType.ReviewReceived] = RoutineEventType.ReviewReceived,
            [DomainEventType.OnlineCheckInCompleted] = RoutineEventType.OnlineCheckinCompleted,
            [DomainEventType.GuestStayChangeRequested] = RoutineEventType.StayChangeRequested,
            [DomainEventType.ServiceRequestAgreed] = RoutineEventType.SupplierJobAgreed,
            [DomainEventType.ServiceRequestDeclined] = RoutineEventType.SupplierJobDeclined,
            [DomainEventType.ServiceRequestQuoteSent] = RoutineEventType.SupplierQuoteReceived,
            [DomainEventType.CleaningCompletionEscalation] = RoutineEventType.CleaningOverdue,
            [DomainEventType.GuestExtraRequested] = RoutineEventType.ExtraRequested,
            [DomainEventType.LateCheckoutConfirmed] = RoutineEventType.LateCheckoutConfirmed,
        };

    private static readonly IReadOnlyDictionary<string, RoutineEventType> TimeTriggerKinds =
        new Dictionary<string, RoutineEventType>(StringComparer.Ordinal)
        {
            [TimeTrigger.BeforeCheckIn] = RoutineEventType.BeforeCheckin,
            [TimeTrigger.AfterCheckIn] = RoutineEventType.AfterCheckin,
            [TimeTrigger.BeforeCheckOut] = RoutineEventType.BeforeCheckout,
            [TimeTrigger.AfterCheckOut] = RoutineEventType.AfterCheckout,
            [TimeTrigger.Weekly] = RoutineEventType.WeeklyRecurrence,
        };

    public static RoutineEventType? Of(DomainEventType type) =>
        DomainEvents.TryGetValue(type, out var routineEventType) ? routineEventType : null;

    public static RoutineEventType? OfTimeTriggerKind(string? kind) =>
        kind is not null && TimeTriggerKinds.TryGetValue(kind, out var routineEventType) ? routineEventType : null;
}
