using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using static Casazen.Core.Services.PlatformInvoiceSdiStatuses;

namespace Casazen.Infrastructure.Services;

public sealed record PlatformBuyer(string? Name, string? Vat, string? FiscalCode, string? Street, string? Civic,
    string? Postal, string? City, string? Province, string? Country, string? Code, string? Pec);

public sealed partial class PlatformFiscalAutomation(AppDbContext db, IConfiguration config, IFatturaPaXmlBuilder xml,
    ISdiEInvoiceProvider provider, IFeatureFlags flags, TimeProvider clock)
{
    private IQueryable<PlatformInvoice> Invoices => db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
    private IQueryable<PlatformInvoiceAttempt> Attempts => db.PlatformInvoiceAttempts.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task ProcessAsync(Guid id, CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation))
            return;

        // Commit the immutable XML and idempotency key before any network call: the provider can accept the file even when its reply is lost.
        await using (var prepare = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PlatformFiscalInvoice, id.ToString("N")), (PostgresAdvisoryLocks.Scope.PlatformFiscalNumber, "CZ")))
        {
            var bill = await Invoices.Include(x => x.Org).SingleAsync(x => x.Id == id, ct);
            if (bill.ApprovedSandbox != null || bill.AutomationKind is null || bill.SdiStatus != Queued)
                return;

            await PrepareAsync(bill, ct);
            bill.SdiStatusUpdatedAt = Now;
            await db.SaveChangesAsync(ct);
            if (prepare is not null) await prepare.CommitAsync(ct);
        }
    }

    private async Task PrepareAsync(PlatformInvoice bill, CancellationToken ct)
    {
        var issuerOrgId = config.GetValue<Guid?>("PlatformBilling:IssuerOrgId");
        var seller = await db.OrgFiscalIssuerProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking().OfOrganizations().SingleOrDefaultAsync(x => x.OrgId == issuerOrgId, ct);
        var issuerOrg = issuerOrgId.HasValue ? await db.Orgs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == issuerOrgId, ct) : null;
        var vat = Vat("IT", seller?.VatNumber ?? issuerOrg?.PartitaIvaNumber ?? issuerOrg?.VatId);
        if (issuerOrg?.OrgType != OrgType.Host || seller is null || seller.CountryCode != "IT" || vat is not { CountryCode: "IT" } || string.IsNullOrWhiteSpace(seller.FatturaPaRegimeCode)
            || string.IsNullOrWhiteSpace(seller.LegalName) || string.IsNullOrWhiteSpace(seller.AddressStreet)
            || string.IsNullOrWhiteSpace(seller.PostalCode) || string.IsNullOrWhiteSpace(seller.City))
        {
            Block(bill, "issuer_incomplete");
            return;
        }

        var buyer = bill.RecipientSnapshot is null ? null : JsonSerializer.Deserialize<PlatformBuyer>(bill.RecipientSnapshot);
        var profile = await db.OrgFiscalIssuerProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .OfOrganization(bill.OrgId).SingleOrDefaultAsync(ct);
        var supplierCommission = bill.AutomationKind == "commission" && !PlatformCommissionKeys.IsGuarantee(bill.CommissionKey);
        var supplier = supplierCommission ? await db.SupplierProfiles.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .FirstOrDefaultAsync(x => x.OrgId == bill.OrgId, ct) : null;
        var country = (buyer?.Country ?? bill.Org.BillingCountry ?? profile?.CountryCode)?.ToUpperInvariant();
        var name = buyer?.Name ?? supplier?.LegalName ?? profile?.LegalName ?? bill.Org.LegalName;
        var address = new FatturaPaAddress(buyer?.Street ?? profile?.AddressStreet ?? "", buyer?.Civic ?? profile?.AddressCivic,
            country == "IT" ? buyer?.Postal ?? profile?.PostalCode ?? "" : FatturaPaParties.ForeignPostalCode,
            buyer?.City ?? profile?.City ?? "", country == "IT" ? buyer?.Province ?? profile?.Province : null, country ?? "");
        var customerVat = Vat(country, buyer?.Vat ?? supplier?.VatNumber ?? profile?.VatNumber ?? bill.Org.VatId ?? bill.Org.PartitaIvaNumber);
        var cf = buyer?.FiscalCode ?? profile?.FiscalCode ?? bill.Org.BillingFiscalCode;
        if ((supplierCommission && (supplier == null || bill.Org.OrgType != OrgType.Supplier))
            || country is not { Length: 2 } || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(address.Street)
            || string.IsNullOrWhiteSpace(address.City) || string.IsNullOrWhiteSpace(address.PostalCode)
            || (customerVat is null && country == "IT" && string.IsNullOrWhiteSpace(cf)))
        {
            Block(bill, "buyer_incomplete");
            return;
        }
        if (bill.AutomationKind == "commission" && !SetCommissionTax(bill, country))
        {
            Block(bill, "commission_tax_review");
            return;
        }
        var rate = bill.VatRatePercent ?? 0;
        var nature = rate == 0 ? config[$"PlatformBilling:VatNature:{bill.VatTreatment}"] : null;
        if (bill.OssApplied || bill.TaxReviewReason is not null || bill.Currency is not { Length: 3 } || bill.TotalAmount <= 0
            || bill.TotalAmount != bill.AmountExVat + bill.VatAmount || (rate == 0 && string.IsNullOrWhiteSpace(nature))
            || Math.Abs(Money(bill.AmountExVat * rate / 100) - bill.VatAmount) > 0.01m)
        {
            Block(bill, bill.TaxReviewReason ?? "tax_review");
            return;
        }

        var day = RomeCalendar.DateInRome(bill.CreatedAt);
        // Global number allocation uses a transaction-scoped lock, including when different tenants issue concurrently.
        var sequence = (await Invoices.MaxAsync(i => i.FiscalSequence, ct) ?? 0) + 1;
        var number = $"CZ/{day.Year}/{sequence:D6}";
        var attemptId = Guid.NewGuid();
        var issuer = new FatturaPaParty(vat, seller.FiscalCode ?? issuerOrg?.FiscalCode, seller.LegalName, null, null,
            new(seller.AddressStreet, seller.AddressCivic, seller.PostalCode, seller.City, seller.Province, "IT"), seller.FatturaPaRegimeCode);
        var party = new FatturaPaParty(customerVat ?? (country == "IT" ? null : new(country, FatturaPaParties.ForeignPrivateCode)), cf, name, null, null, address);
        var label = bill.AutomationKind == "commission" ? PlatformCommissionKeys.InvoiceLine(bill.CommissionKey) : $"{PlatformInvoiceOrigins.InvoiceLine(bill.Origin)} {bill.StripeInvoiceNumber ?? bill.StripeInvoiceId}";
        var input = new FatturaPaInput(vat, SdiFileNames.Progressive(attemptId), issuer, party,
            country == "IT" ? buyer?.Code ?? bill.Org.BillingSdiRecipientCode ?? "0000000" : "XXXXXXX",
            country == "IT" && (buyer?.Code ?? bill.Org.BillingSdiRecipientCode) is null or "0000000" ? buyer?.Pec ?? bill.Org.BillingPecEmail : null, "TD01", number, day, bill.Currency.ToUpperInvariant(),
            [new(1, label, 1, bill.AmountExVat, bill.AmountExVat, rate, nature)],
            [new(rate, nature, bill.AmountExVat, bill.VatAmount)], 0, bill.TotalAmount, null);
        try
        {
            AddAttempt(bill, seller.Id, attemptId, input, 1, null);
            bill.FiscalDate = day;
            bill.FiscalSequence = sequence;
            bill.FiscalNumber = number;
        }
        catch (DomainException ex)
        {
            Block(bill, ex.Code ?? "xml_invalid");
        }
    }

    private static FatturaPaId? Vat(string? country, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || country is null) return null;
        value = value.Trim().ToUpperInvariant();
        if (value.Length > 2 && char.IsAsciiLetter(value[0]) && char.IsAsciiLetter(value[1]))
            return new(value[..2], value[2..]);
        return new(country, value);
    }

    private bool SetCommissionTax(PlatformInvoice bill, string country)
    {
        var rate = config.GetValue<decimal?>("SupplierPayments:CommissionVatPercent");
        var inclusive = config.GetValue<bool?>("PlatformBilling:CommissionIncludesVat");
        if (country != "IT" || rate is null or <= 0 or > 100 || !inclusive.HasValue || bill.CommissionAmount is not > 0)
            return false;
        // A guarantee has already been collected at checkout. Never add VAT on top of the paid amount.
        if (PlatformCommissionKeys.IsGuarantee(bill.CommissionKey) && !inclusive.Value) return false;
        var amount = bill.CommissionAmount.Value;
        bill.VatRatePercent = rate;
        bill.AmountExVat = inclusive.Value ? Money(amount / (1 + rate.Value / 100)) : amount;
        bill.VatAmount = inclusive.Value ? amount - bill.AmountExVat : Money(amount * rate.Value / 100);
        bill.TotalAmount = bill.AmountExVat + bill.VatAmount;
        bill.VatTreatment = PlatformInvoiceVatTreatments.Taxed;
        return true;
    }

    private static decimal Money(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static void Block(PlatformInvoice bill, string reason)
    {
        bill.SdiStatus = PlatformInvoiceSdiStatuses.Review;
        bill.SdiError = reason;
    }

    private void AddAttempt(PlatformInvoice bill, Guid issuerProfileId, Guid id, FatturaPaInput input, int revision, string? actor)
    {
        var content = xml.Build(input);
        db.PlatformInvoiceAttempts.Add(new()
        {
            Id = id,
            IssuerProfileId = issuerProfileId,
            OrgId = bill.OrgId,
            InvoiceId = bill.Id,
            Revision = revision,
            Xml = content,
            InputJson = JsonSerializer.Serialize(input),
            CorrectedBy = actor,
            CreatedAt = Now,
        });
        bill.SdiStatus = Ready;
        bill.SdiTransmissionId = null;
        bill.SdiError = null;
        bill.SdiStatusUpdatedAt = Now;
    }

    public async Task DispatchAsync(Guid id, CancellationToken ct, bool pollOnly = false)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation)) return;
        await using var tx = await LockAsync(id, ct);
        var bill = await Invoices.SingleAsync(i => i.Id == id, ct);
        if (bill.ApprovedSandbox != null || bill.AutomationKind is null || (pollOnly && bill.SdiStatus != Submitted) || bill.SdiStatus is not (Ready or Submitted)) return;
        var attempt = await Attempts.Where(a => a.InvoiceId == id).OrderByDescending(a => a.Revision).FirstAsync(ct);
        bill.SdiStatusUpdatedAt = Now;
        if (!provider.IsConfigured)
        {
            bill.SdiError = "provider_unconfigured";
        }
        else if (bill.SdiStatus == Ready)
        {
            var submission = Submission(bill, attempt);
            var response = await provider.PlatformChannel().SubmitDocumentAsync(submission, ct);
            if (response.Accepted && !string.IsNullOrWhiteSpace(response.TransmissionId))
            {
                bill.SdiTransmissionId = attempt.TransmissionId = response.TransmissionId;
                bill.SdiStatus = attempt.Status = Submitted;
                attempt.SubmittedAt = Now;
                bill.SdiError = attempt.ErrorCode = null;
            }
            else
            {
                bill.SdiError = attempt.ErrorCode = response.Error ?? "provider_error";
                if (response.Error != SdiSubmissionErrors.ProviderError) bill.SdiStatus = attempt.Status = Failed;
            }
        }
        else if (attempt.TransmissionId is not null)
        {
            SetOutcome(bill, attempt, await provider.GetStatusAsync(attempt.TransmissionId, ct));
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }

    private static SdiDocumentSubmission Submission(PlatformInvoice bill, PlatformInvoiceAttempt attempt)
    {
        var input = JsonSerializer.Deserialize<FatturaPaInput>(attempt.InputJson)!;
        return new SdiDocumentSubmission(bill.OrgId, attempt.Id, attempt.IssuerProfileId, input.Transmitter.Code, input.Issuer.Denomination!,
            SdiFileNames.Of(input.Transmitter.CountryCode, input.Transmitter.Code, attempt.Id), attempt.Xml);
    }

    /// <summary>Preserve only the immutable revision actually delivered. CasaZen is the issuer, not its customer.</summary>
    public async Task<bool> PreserveAsync(Guid id, CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation) || !provider.IsPreservationConfigured) return false;
        await using var tx = await LockAsync(id, ct);
        var bill = await Invoices.SingleAsync(i => i.Id == id, ct);
        if (bill.ApprovedSandbox != null || bill.AutomationKind is null || bill.SdiStatus != Delivered || bill.SdiTransmissionId is not { Length: > 0 } transmission ||
            bill.SdiPreservationReceipt is not null) return false;
        var attempt = await Attempts.SingleAsync(a => a.InvoiceId == id && a.TransmissionId == transmission && a.Status == Delivered, ct);
        bill.SdiPreservationAttemptedAt = Now;
        var receipt = await provider.PreserveAsync(Submission(bill, attempt), transmission, ct);
        if (receipt is { Length: > 0 and <= 200 } && !string.IsNullOrWhiteSpace(receipt) && !receipt.Any(char.IsControl))
        {
            bill.SdiPreservationReceipt = receipt;
            bill.SdiPreservedAt = Now;
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return bill.SdiPreservationReceipt is not null;
    }

    public async Task<bool> NotifyAsync(SdiNotification notification, CancellationToken ct)
    {
        var id = await Attempts.AsNoTracking().Where(a => a.TransmissionId == notification.TransmissionId).Select(a => (Guid?)a.InvoiceId).SingleOrDefaultAsync(ct);
        if (!id.HasValue) return false;
        await using var tx = await LockAsync(id.Value, ct);
        var bill = await Invoices.SingleAsync(i => i.Id == id, ct);
        var attempt = await Attempts.SingleAsync(a => a.TransmissionId == notification.TransmissionId, ct);
        if (bill.ApprovedSandbox == null && bill.SdiTransmissionId == attempt.TransmissionId && bill.SdiStatus == Submitted)
        {
            SetOutcome(bill, attempt, notification.Outcome);
            await db.SaveChangesAsync(ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return true;
    }

    private void SetOutcome(PlatformInvoice bill, PlatformInvoiceAttempt attempt, SdiStatusResult outcome)
    {
        if (outcome.Status is not (SdiOutcomeKind.Rejected or SdiOutcomeKind.Delivered)) return;
        bill.SdiStatus = attempt.Status = outcome.Status == SdiOutcomeKind.Rejected ? Rejected : Delivered;
        bill.SdiError = attempt.ErrorCode = outcome.Status == SdiOutcomeKind.Rejected ? outcome.ErrorCode ?? "sdi_rejected" : null;
        bill.SdiStatusUpdatedAt = attempt.OutcomeAt = Now;
        bill.AssignedTo = null;
        bill.AssignedAt = null;
    }

    public async Task<bool> StaffActionAsync(Guid id, string actor, string action, string? code, CancellationToken ct, string? vatNumber = null, string? fiscalCode = null)
    {
        await using var tx = await LockAsync(id, ct);
        var bill = await Invoices.SingleOrDefaultAsync(i => i.Id == id && i.AutomationKind != null && i.DraftJson == null && i.ApprovedSandbox == null, ct);
        if (bill is null) return false;
        if (action == "claim" && bill.SdiStatus == Rejected && (bill.AssignedTo == null || bill.AssignedTo == actor))
        {
            bill.AssignedTo = actor;
            bill.AssignedAt ??= Now;
        }
        else if (action == "correct" && bill.SdiStatus == Rejected && bill.AssignedTo == actor)
        {
            var prior = await Attempts.Where(a => a.InvoiceId == id).OrderByDescending(a => a.Revision).FirstAsync(ct);
            var input = JsonSerializer.Deserialize<FatturaPaInput>(prior.InputJson)!;
            if (input.Recipient.Address.CountryCode != "IT" || (code != null && !RecipientCode().IsMatch(code))
                || (vatNumber != null && !ItalianVatNumber().IsMatch(vatNumber))
                || (fiscalCode != null && !ItalianFiscalCode().IsMatch(fiscalCode))) return false;
            code ??= input.RecipientCode;
            var recipient = input.Recipient with
            {
                VatId = vatNumber == null ? input.Recipient.VatId : Vat("IT", vatNumber),
                FiscalCode = fiscalCode ?? input.Recipient.FiscalCode,
            };
            if (code == input.RecipientCode && recipient == input.Recipient) return false;
            if (bill.SdiError == "00311" && code == input.RecipientCode) return false;
            var attemptId = Guid.NewGuid();
            AddAttempt(bill, prior.IssuerProfileId, attemptId, input with { Recipient = recipient, RecipientCode = code, RecipientPec = code == "0000000" ? input.RecipientPec : null, ProgressivoInvio = SdiFileNames.Progressive(attemptId) }, prior.Revision + 1, actor);
        }
        else if (action == "retry" && bill.SdiStatus is Failed or PlatformInvoiceSdiStatuses.Review)
        {
            if (bill.FiscalNumber is null)
                bill.SdiStatus = Queued;
            else
            {
                var last = await Attempts.Where(a => a.InvoiceId == id).OrderByDescending(a => a.Revision).FirstAsync(ct);
                bill.SdiStatus = last.Status = Ready;
            }
            bill.SdiError = null;
        }
        else return false;
        bill.SdiStatusUpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return true;
    }

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAsync(Guid id, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.PlatformFiscalInvoice, id.ToString("N")));

    [GeneratedRegex("^(IT)?[0-9]{11}$", RegexOptions.CultureInvariant)]
    private static partial Regex ItalianVatNumber();

    [GeneratedRegex("^([0-9]{11}|[A-Z0-9]{16})$", RegexOptions.CultureInvariant)]
    private static partial Regex ItalianFiscalCode();

    [GeneratedRegex("^[A-Z0-9]{7}$", RegexOptions.CultureInvariant)]
    private static partial Regex RecipientCode();
}
