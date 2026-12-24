namespace Casazen.Core.Entities.Enums;

public enum RoutineActionType
{
    MessageToGuest,

    NotifyOwner,
    NotifyStaff,
    NotifyTeam,

    CreateActivity,

    SendAccessCode,

    RequestReview,

    AddTag,

    Wait,

    CreateCleaningRequest,

    ApplyStayChange
}

public enum RoutineEventType
{
    BookingNew,
    BookingConfirmed,
    BookingModified,
    BookingCanceled,

    BeforeCheckin,
    AfterCheckin,
    BeforeCheckout,
    AfterCheckout,

    CheckinOccurred,
    CheckoutOccurred,

    OnlineCheckinCompleted,
    IdVerificationCompleted,

    AlloggiatiReceiptArrived,

    GuestMessageReceived,
    ReviewReceived,

    PaymentSucceeded,
    PaymentFailed,

    ActivityCompleted,

    WeeklyRecurrence,

    StayChangeRequested,

    SupplierJobAgreed,
    SupplierJobDeclined,
    SupplierQuoteReceived,
    CleaningOverdue,

    ExtraRequested,
    LateCheckoutConfirmed
}
