using Casazen.Core.Entities;

namespace Casazen.Infrastructure.Services;

public interface IPlatformStripeHistory
{
    Task<PlatformBuyer?> GetAsync(PlatformInvoice invoice, CancellationToken ct);
}

public sealed record PlatformSettings(
    Guid Version,
    string LegalName,
    string VatNumber,
    string FiscalCode,
    string Regime,
    string Street,
    string Civic,
    string Postal,
    string City,
    string Province,
    string Series,
    int LastNumber,
    decimal? CommissionVatPercent,
    bool? CommissionIncludesVat,
    bool Enabled,
    string Preservation);

public sealed record PlatformSetup(
    PlatformSettings Settings,
    bool Sandbox,
    bool HasToken,
    bool IssuerReady,
    bool ChannelReady,
    string[] Problems,
    DateOnly? StoragePaidUntil = null,
    string? StorageCheck = null,
    DateTime? TokenSetAt = null,
    DateTime? UpdatedAt = null,
    string? UpdatedByName = null)
{
    public bool PreservationReady => Settings.Preservation == "external" ||
        Settings.Preservation == "openapi" && ChannelReady && StorageCheck == "ok";
}

public sealed record PlatformSettingsUpdate(
    PlatformSettings Settings,
    string? Token = null,
    bool ClearToken = false)
{
    public override string ToString() => nameof(PlatformSettingsUpdate);
}

public sealed record PlatformConnection(
    bool Ok,
    string Code);

public sealed record PlatformRecipient(
    string Name,
    string Vat,
    string FiscalCode,
    string Street,
    string Civic,
    string Postal,
    string City,
    string Province,
    string Country,
    string Code,
    string Pec);

public sealed record PlatformDraftLine(
    string Description,
    decimal Quantity,
    decimal UnitPrice,
    decimal VatRate,
    string Nature);

public sealed record PlatformDraft(
    Guid Id,
    Guid Version,
    Guid OrgId,
    Guid? CreditForId,
    DateOnly Date,
    PlatformRecipient Recipient,
    PlatformDraftLine[] Lines,
    decimal Stamp,
    string TaxReviewNote,
    bool Reconciled);

public sealed record PlatformDraftView(
    PlatformDraft Draft,
    string Kind,
    string? Origin,
    string? TaxReviewReason,
    bool RequiresReconciliation,
    string Currency,
    decimal Net,
    decimal Vat,
    decimal Total,
    decimal? ExpectedTotal,
    string[] Errors,
    string? PreviewXml,
    string? PreviewHash,
    bool CanIssue,
    bool Sandbox,
    string? FiscalNumber,
    string OrgName);

public sealed record PlatformIssue(
    Guid Id,
    Guid Version,
    string PreviewHash,
    bool Confirm);
