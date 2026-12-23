using Casazen.Core.Entities;
using Casazen.Core.Fiscal;
using Casazen.Infrastructure.Services;

namespace Casazen.Web.DTOs.Admin;

/// <summary>
/// A CasaZen SaaS invoice in the admin e-invoicing queue (PL-13): the tax computed by Stripe Tax, the review flag and
/// the SDI status, with the org's e-invoice data. Name and address of the customer are on the Stripe invoice.
/// </summary>
public sealed record PlatformEventDto(string Action, DateTime At, string? ActorName = null);

public class PlatformInvoiceAdminDto
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string OrgName { get; set; } = string.Empty;
    public string? AutomationKind { get; set; }
    public string Origin { get; set; } = PlatformInvoiceOrigins.Subscription;
    public string? FiscalNumber { get; set; }
    public DateOnly? FiscalDate { get; set; }
    public decimal? CommissionAmount { get; set; }
    public string? StripeInvoiceId { get; set; }
    public string? StripeInvoiceNumber { get; set; }
    public string? Currency { get; set; }
    public decimal AmountExVat { get; set; }
    public decimal VatAmount { get; set; }
    public decimal TotalAmount { get; set; }
    public string VatTreatment { get; set; } = string.Empty;
    public bool OssApplied { get; set; }
    public string? CustomerCountry { get; set; }
    public string? TaxCountry { get; set; }
    public decimal? VatRatePercent { get; set; }
    public string? TaxabilityReasons { get; set; }
    public string? CustomerVatIdVerification { get; set; }
    public string? TaxReviewReason { get; set; }
    public string SdiStatus { get; set; } = string.Empty;
    public string? SdiTransmissionId { get; set; }
    public string? SdiError { get; set; }
    public DateTime? SdiStatusUpdatedAt { get; set; }
    public string? VatId { get; set; }
    public string? SdiRecipientCode { get; set; }
    public string? PecEmail { get; set; }
    public string? FiscalCode { get; set; }
    public DateTime CreatedAt { get; set; }

    public bool HasDraft { get; set; }
    public Guid? CreditForId { get; set; }
    public string? DispatchState { get; set; }
    public bool? ApprovedSandbox { get; set; }
    public bool HasReceipt { get; set; }
    public DateTime? SdiPreservedAt { get; set; }
    public string? SdiPreservationReceipt { get; set; }
    public PlatformEventDto[] Events { get; set; } = [];

    /// <summary>Month of the commissions (<c>yyyy-MM</c>), only on a commission invoice.</summary>
    public string? CommissionPeriod { get; set; }
    public bool CommissionGuarantee { get; set; }

    public static PlatformInvoiceAdminDto From(PlatformInvoice invoice, IReadOnlyDictionary<string, string>? actorNames = null) => new()
    {
        Id = invoice.Id,
        HasDraft = invoice.DraftJson is not null,
        CreditForId = invoice.CreditForId,
        DispatchState = invoice.DispatchState,
        ApprovedSandbox = invoice.ApprovedSandbox,
        HasReceipt = invoice.Receipt is not null,
        SdiPreservedAt = invoice.SdiPreservedAt,
        SdiPreservationReceipt = invoice.SdiPreservationReceipt,
        Events = PlatformInvoiceHistory.Read(invoice).Select(e => new PlatformEventDto(
            e.Action, e.At, e.Actor is null ? null : actorNames?.GetValueOrDefault(e.Actor))).ToArray(),
        CommissionPeriod = invoice.CommissionKey is null ? null : PlatformCommissionKeys.Month(invoice.CommissionKey),
        CommissionGuarantee = PlatformCommissionKeys.IsGuarantee(invoice.CommissionKey),
        OrgId = invoice.OrgId,
        OrgName = invoice.Org?.Name ?? string.Empty,
        AutomationKind = invoice.AutomationKind,
        Origin = PlatformInvoiceOrigins.Of(invoice.Origin, invoice.AutomationKind),
        FiscalNumber = invoice.FiscalNumber,
        FiscalDate = invoice.FiscalDate,
        CommissionAmount = invoice.CommissionAmount,
        StripeInvoiceId = invoice.StripeInvoiceId,
        StripeInvoiceNumber = invoice.StripeInvoiceNumber,
        Currency = invoice.Currency,
        AmountExVat = invoice.AmountExVat,
        VatAmount = invoice.VatAmount,
        TotalAmount = invoice.TotalAmount,
        VatTreatment = invoice.VatTreatment,
        OssApplied = invoice.OssApplied,
        CustomerCountry = invoice.CustomerCountry,
        TaxCountry = invoice.TaxCountry,
        VatRatePercent = invoice.VatRatePercent,
        TaxabilityReasons = invoice.TaxabilityReasons,
        CustomerVatIdVerification = invoice.CustomerVatIdVerification,
        TaxReviewReason = invoice.TaxReviewReason,
        SdiStatus = invoice.SdiStatus,
        SdiTransmissionId = invoice.SdiTransmissionId,
        SdiError = invoice.SdiError,
        SdiStatusUpdatedAt = invoice.SdiStatusUpdatedAt,
        VatId = invoice.Org?.VatId,
        SdiRecipientCode = invoice.Org?.BillingSdiRecipientCode,
        PecEmail = invoice.Org?.BillingPecEmail,
        FiscalCode = invoice.Org?.BillingFiscalCode,
        CreatedAt = invoice.CreatedAt,
    };
}

public class MarkSdiIssuedManuallyRequest
{
    /// <summary>Reference of the e-invoice issued by hand (SDI file name, invoice number): required, at most 255 characters.</summary>
    public string Reference { get; set; } = string.Empty;
}

public sealed record PlatformInvoiceSdiConfigDto(bool Configured, string? ProviderName);

public sealed record SubmitPlatformInvoiceRequest(string Xml);

public sealed record PlatformInvoiceSdiStatusDto(string Status, string? ErrorCode);
