using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.GuestPortal;

public enum GuestHostExtraPricing { Fixed, PerNight, PerGuest, PerUnit }
public enum GuestHostExtraCalendar { None, EarlyCheckIn, LateCheckOut }
public enum GuestHostExtraStatus { Requested, ReadyToPay, Paid, Declined, Fulfilled, Cancelled, AwaitingAuthorization, CapturePending, PendingBookingPayment }
public enum GuestExtraDeclineReason { Date, NotReady, Other }
public enum GuestExtraClosedReason { Declined, GuestCancelled, PaymentLapsed, NotDecided }

public sealed class GuestHostExtra : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid[] PropertyIds { get; set; } = [];
    [MaxLength(120)] public string Name { get; set; } = "";
    [MaxLength(2000)] public string Description { get; set; } = "";
    public string? TranslationsJson { get; set; }
    [Precision(12, 2)] public decimal Price { get; set; }
    public GuestHostExtraPricing Pricing { get; set; }
    public int? Inventory { get; set; }
    public int CutoffHours { get; set; }
    public bool DuringStay { get; set; }
    public bool RequiresApproval { get; set; }
    public GuestHostExtraCalendar Calendar { get; set; }
    public TimeOnly? DefaultTime { get; set; }
}

public sealed class GuestHostExtraOrder : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid BookingId { get; set; }
    public Guid ExtraId { get; set; }
    [MaxLength(120)] public string Name { get; set; } = "";
    public int Quantity { get; set; }
    [Precision(12, 2)] public decimal Amount { get; set; }
    [MaxLength(3)] public string Currency { get; set; } = "";
    public Guid? SupplementToDocumentId { get; set; }
    public GuestHostExtraStatus Status { get; set; }
    public GuestHostExtraCalendar? AgreedCalendar { get; set; }
    public TimeOnly? AgreedTime { get; set; }
    public DateTime CreatedAt { get; set; }
    [MaxLength(120)] public string? StripeIntentId { get; set; }
    [MaxLength(120)] public string? StripeAccountId { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? PaymentDueAt { get; set; }
    public int PaymentRemindersSent { get; set; }
    public bool NeedsApproval { get; set; }
    [MaxLength(GuestNoteMaxLength)] public string? GuestNote { get; set; }
    public DateTime? ServiceStartsAt { get; set; }
    public DateTime? HostRemindedAt { get; set; }
    public GuestExtraDeclineReason? DeclineReason { get; set; }
    [MaxLength(DeclineMessageMaxLength)] public string? DeclineMessage { get; set; }
    public GuestExtraClosedReason? ClosedReason { get; set; }
    public DateTime? ClosedAt { get; set; }
    public DateTime? PaidAt { get; set; }

    // Set when the host adds the charge from the booking: the guest can pay it but neither drop nor change it.
    [MaxLength(AddedByUserIdMaxLength)] public string? AddedByUserId { get; set; }
    public PaymentMethod? CollectedWith { get; set; }
    public DateTime? ProviderAvailableOn { get; set; }
    public int ProviderFeeFetchAttempts { get; set; }

    public bool IsHostCharge => AddedByUserId is not null;

    // Bundled in the payment of a direct checkout: such an order never has a payment of its own.
    public bool IsPaidWithBooking => !IsHostCharge && StripeIntentId is null && CollectedWith is null
        && Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled or GuestHostExtraStatus.PendingBookingPayment;

    public const int AddedByUserIdMaxLength = 255;
    public const int GuestNoteMaxLength = 300;
    public const int DeclineMessageMaxLength = 500;
}
