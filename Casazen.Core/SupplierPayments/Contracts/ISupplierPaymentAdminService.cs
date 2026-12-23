using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

/// <summary>The filters of the admin list of the service payments (<c>GET api/admin/supplier-payments</c>).</summary>
/// <param name="Status">Only the payments in this state (<c>NeedsReview</c> is the work queue of an admin).</param>
/// <param name="SupplierOrgId">Only the payments of this supplier.</param>
/// <param name="Late">True: only the payments flagged late; false: only the ones that are not.</param>
/// <param name="CreatedFrom">Only the payments created at or after this instant (UTC).</param>
/// <param name="CreatedTo">Only the payments created before this instant (UTC).</param>
/// <param name="Page">1-based page.</param>
/// <param name="PageSize">1 to <c>ServicePaymentLimits.AdminMaxPageSize</c>.</param>
public sealed record AdminServicePaymentQuery(
    ServicePaymentStatus? Status,
    Guid? SupplierOrgId,
    bool? Late,
    DateTime? CreatedFrom,
    DateTime? CreatedTo,
    int Page,
    int PageSize,
    AdminServicePaymentView View = AdminServicePaymentView.All);

/// <summary>Where the money is, in words that exclude each other: a payment that needs a person is only under <c>Review</c>.</summary>
public enum AdminServicePaymentView
{
    All,

    Review,

    Held,

    Paid,

    Refunded,
}

public sealed record AdminServicePaymentCounts(int All, int Review, int Held, int Paid, int Refunded);

/// <summary>
/// One service payment as the admin sees it: gross, commission, net, what was refunded and the commission that went back with it
/// (in proportion, <c>SupplierCommission.FeeRefundedCents</c>; for the money CasaZen holds, all of it only when everything went back).
/// Ids of the supplier and the payer org and their names; no email, no phone, no address. The last members are the money CasaZen holds
/// (SP-15c-a): empty for a direct charge.
/// </summary>
/// <param name="FundsModel">Whose money the payment is in flight: the supplier's (a direct charge) or CasaZen's (held).</param>
/// <param name="CapturedAt">When the card was charged (held money).</param>
/// <param name="ReleaseAt">When the money is due to the supplier; empty until the work is completed.</param>
/// <param name="ReleasedAt">When the supplier was paid.</param>
/// <param name="StripeTransferId">The transfer that paid the supplier.</param>
/// <param name="TransferAttempts">Transfers Stripe refused so far.</param>
/// <param name="TransferFailureCode">Why the last transfer did not go (a Stripe code or <c>account_not_ready</c>).</param>
/// <param name="TransferNextAttemptAt">When the release job tries the transfer again.</param>
/// <param name="CardDisputeId">The card dispute (a chargeback) Stripe opened on the charge, if any: after the release it is CasaZen's loss.</param>
/// <param name="CardDisputeStatus">Stripe's status of the card dispute.</param>
/// <param name="CardDisputeAt">When Stripe last told about the card dispute.</param>
public sealed record AdminServicePaymentItem(
    Guid Id,
    Guid ServiceRequestId,
    Guid SupplierOrgId,
    string SupplierName,
    Guid? PayerOrgId,
    string? PayerName,
    ServicePaymentStatus Status,
    ServicePaymentChannel? PaidVia,
    int AmountCents,
    string Currency,
    decimal CommissionPercent,
    int ApplicationFeeCents,
    int NetCents,
    int RefundedCents,
    int CommissionRefundedCents,
    DateTime? RequestedAt,
    DateTime? LateAt,
    DateTime? PaidAt,
    string? FailureCode,
    string? StripePaymentIntentId,
    string? ConnectedAccountId,
    DateTime CreatedAt,
    ServiceFundsModel FundsModel = ServiceFundsModel.DirectCharge,
    DateTime? CapturedAt = null,
    DateTime? ReleaseAt = null,
    DateTime? ReleasedAt = null,
    string? StripeTransferId = null,
    int TransferAttempts = 0,
    string? TransferFailureCode = null,
    DateTime? TransferNextAttemptAt = null,
    string? CardDisputeId = null,
    string? CardDisputeStatus = null,
    DateTime? CardDisputeAt = null)
{
    public DateTime? AuthorizedAt { get; init; }
    public string? PropertyName { get; init; }
    public string? StripeChargeId { get; init; }
    public string? TransferGroup { get; init; }
    public string? ServiceName { get; init; }
    public string? Category { get; init; }
    public bool RefundFailed { get; init; }
    public DateTime? CardDisputeDueBy { get; init; }
    public string? RequestNumber { get; init; }
}

public sealed record AdminServicePaymentDetail(AdminServicePaymentItem Payment, IReadOnlyList<ServiceRequestPaymentRefund> Refunds);

/// <summary>
/// The commission applied to a supplier (<c>GET/PUT api/admin/suppliers/{orgId}/commission</c>).
/// </summary>
/// <param name="PlatformPercent">The platform's percentage (<c>SupplierPayments:CommissionPercent</c>).</param>
/// <param name="OverridePercent">The supplier's own percentage; null when it has none.</param>
/// <param name="OverrideUntil">When the override stops; null = it has no end.</param>
/// <param name="OverrideActive">The override is in force now (it exists and has not ended).</param>
/// <param name="EffectivePercent">What a payment created now is charged.</param>
public sealed record SupplierCommissionSetting(
    Guid SupplierOrgId,
    decimal PlatformPercent,
    decimal? OverridePercent,
    DateTime? OverrideUntil,
    bool OverrideActive,
    decimal EffectivePercent);

public static class CommissionExportRowType
{
    public const string Payment = "payment";

    public const string Refund = "refund";

    public const string Retained = "retained";
}

/// <summary>One line of the monthly commission export.</summary>
/// <param name="Type"><see cref="CommissionExportRowType"/>: a payment collected through Stripe (direct charge), a refund of one, or the commission retained from money CasaZen held.</param>
/// <param name="Date">The day, in Rome, the payment was paid or the refund succeeded.</param>
/// <param name="SupplierVatNumber">The supplier's P.IVA as it is on its profile: the fiscal datum the invoice and a future DAC7 report need.</param>
/// <param name="GrossCents">What the payer paid (negative for a refund: what was given back).</param>
/// <param name="CommissionCents">CasaZen's commission (negative for a refund: the part that went back).</param>
/// <param name="NetCents">Gross minus commission: what the supplier gets before Stripe's own fees.</param>
/// <param name="Guaranteed">The commission is the CasaZen guarantee the payer added to the supplier's price: CasaZen invoices it to the payer.</param>
public sealed record CommissionExportRow(
    string Type,
    DateOnly Date,
    Guid PaymentId,
    Guid ServiceRequestId,
    Guid SupplierOrgId,
    string SupplierName,
    string? SupplierVatNumber,
    Guid? PayerOrgId,
    string? PayerName,
    string Currency,
    long GrossCents,
    decimal CommissionPercent,
    long CommissionCents,
    long NetCents,
    bool Guaranteed = false);

/// <summary>The commission of one month, for the manual invoice (<c>GET api/admin/supplier-payments/export</c>).</summary>
/// <param name="VatPercent">The VAT rate in the configuration; <b>empty</b> until the tax consultant decides (D4). Shown, never applied.</param>
public sealed record CommissionExport(int Year, int Month, decimal? VatPercent, IReadOnlyList<CommissionExportRow> Rows);

public interface ISupplierPaymentAdminService
{
    Task<(IReadOnlyList<AdminServicePaymentItem> Items, int Total)> ListAsync(
        AdminServicePaymentQuery query,
        CancellationToken cancellationToken = default);

    Task<AdminServicePaymentCounts> CountAsync(CancellationToken cancellationToken = default);

    Task<AdminServicePaymentDetail> GetAsync(Guid paymentId, CancellationToken cancellationToken = default);

    Task<SupplierCommissionSetting> GetCommissionAsync(Guid supplierOrgId, CancellationToken cancellationToken = default);

    Task<SupplierCommissionSetting> SetCommissionAsync(
        Guid supplierOrgId,
        decimal? percent,
        DateTime? until,
        string reason,
        string actorUserId,
        CancellationToken cancellationToken = default);

    Task<CommissionExport> ExportCommissionsAsync(int year, int month, CancellationToken cancellationToken = default);
}
