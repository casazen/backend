using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Fiscal.Services;
using Casazen.Infrastructure.Platform.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;

namespace Casazen.Infrastructure.Services;

public sealed record PlatformInvoicePage(IReadOnlyList<PlatformInvoice> Items, int TotalCount);

public sealed record PlatformInvoiceFilter(Guid? OrgId = null, string? Search = null, string? Origin = null, bool? TaxReviewOnly = null);

public sealed record PlatformInvoiceCounts(int All, IReadOnlyDictionary<string, int> States);

/// <summary>
/// CasaZen SaaS invoices (PL-13, A1-08): records a paid Stripe invoice with the tax computed by Stripe Tax and tracks
/// its Italian e-invoice (SDI) honestly: submitted by a configured <see cref="ISdiEInvoiceProvider"/>, otherwise
/// "to be issued manually" until a platform admin declares it issued.
/// </summary>
public interface IPlatformInvoiceService
{
    /// <summary>
    /// Records <paramref name="invoice"/> for <paramref name="org"/> inside the Stripe event transaction. Reads the tax
    /// rates (and, for a reverse charge, the customer's tax ids) from Stripe: a Stripe error rolls the event back and
    /// Hangfire retries it. Returns the new row; the caller saves it.
    /// </summary>
    Task<PlatformInvoice> RecordPaidInvoiceAsync(Invoice invoice, Org org, CancellationToken cancellationToken = default);

    /// <summary>
    /// After the event is committed: submits a <see cref="PlatformInvoiceSdiStatuses.Pending"/> invoice to the configured
    /// provider and stores the outcome. Never throws for a provider error: the invoice becomes
    /// <see cref="PlatformInvoiceSdiStatuses.Failed"/> and stays visible in the admin queue.
    /// </summary>
    Task SubmitToSdiAsync(Guid platformInvoiceId, CancellationToken cancellationToken = default);

    string? SdiProviderName { get; }

    Task<SdiStatusResult?> GetSdiStatusAsync(Guid platformInvoiceId, CancellationToken cancellationToken = default);

    Task<PlatformInvoice> SubmitXmlAsync(Guid platformInvoiceId, string xml, CancellationToken cancellationToken = default);

    Task<PlatformInvoicePage> ListAsync(string? sdiStatus, bool? taxReviewOnly, int page, int pageSize, Guid? orgId, string? search, CancellationToken cancellationToken = default, string? origin = null, string? state = null);

    /// <summary>How many invoices are in each <see cref="PlatformInvoiceStates"/>, with the other filters of the list applied.</summary>
    Task<PlatformInvoiceCounts> CountAsync(PlatformInvoiceFilter filter, CancellationToken cancellationToken = default);

    /// <summary>Names of the staff in the history of the invoices, by account id. An event of the system has no name.</summary>
    Task<IReadOnlyDictionary<string, string>> ActorNamesAsync(IEnumerable<PlatformInvoice> invoices, CancellationToken cancellationToken = default);

    /// <summary>
    /// A platform admin declares the e-invoice issued by hand, with its reference (e.g. the SDI file name or the number
    /// of the invoice in the accounting software). 404 when missing, 409 when already submitted or issued.
    /// </summary>
    Task<PlatformInvoice> MarkSdiIssuedManuallyAsync(Guid platformInvoiceId, string reference, CancellationToken cancellationToken = default);
}

public sealed class PlatformInvoiceService(
    AppDbContext dbContext,
    IStripeBillingService stripeBillingService,
    ISdiEInvoiceProvider sdiProvider,
    ILogger<PlatformInvoiceService> logger,
    IFeatureFlags? flags = null,
    IConfiguration? configuration = null) : IPlatformInvoiceService
{
    public const string SdiAlreadyIssuedCode = "platform_invoice_sdi_already_issued";
    public const string SdiAlreadyIssuedMessageKey = "PlatformInvoiceSdiAlreadyIssued";

    private string? LegacyIssuerVat => sdiProvider.IsConfigured && sdiProvider.RequiresPlatformInvoiceXml
        && flags?.IsEnabled(FeatureFlags.SdiSubmission) == true
        ? PlatformInvoiceXml.IssuerVat(configuration?["Billing:VatNumber"])
        : null;

    public string? SdiProviderName => LegacyIssuerVat is not null ? sdiProvider.Name : null;

    public async Task<PlatformInvoice> RecordPaidInvoiceAsync(Invoice invoice, Org org, CancellationToken cancellationToken = default)
    {
        var rateIds = PlatformInvoiceTaxClassifier.TaxRateIdsOf(invoice);
        var rates = rateIds.Count == 0
            ? []
            : await stripeBillingService.GetTaxRatesAsync(rateIds, cancellationToken);

        IReadOnlyList<StripeCustomerTaxId>? customerTaxIds = null;
        if (PlatformInvoiceTaxClassifier.HasReverseCharge(invoice) && !string.IsNullOrWhiteSpace(invoice.CustomerId))
            customerTaxIds = await stripeBillingService.ListCustomerTaxIdsAsync(invoice.CustomerId, cancellationToken);

        var tax = PlatformInvoiceTaxClassifier.Classify(invoice, rates, customerTaxIds);
        var now = DateTime.UtcNow;
        var platformInvoice = new PlatformInvoice
        {
            OrgId = org.Id,
            Origin = PlatformInvoiceOrigins.FromStripe(
                invoice.Metadata?.GetValueOrDefault(PlatformInvoiceOrigins.MetadataKey),
                invoice.Parent?.SubscriptionDetails?.Metadata?.GetValueOrDefault(PlatformInvoiceOrigins.MetadataKey),
                !string.IsNullOrWhiteSpace(invoice.Parent?.SubscriptionDetails?.SubscriptionId)),
            StripeInvoiceId = invoice.Id,
            StripeInvoiceNumber = invoice.Number,
            Currency = invoice.Currency,
            AmountExVat = tax.AmountExVat,
            VatAmount = tax.VatAmount,
            TotalAmount = tax.TotalAmount,
            VatTreatment = tax.VatTreatment,
            OssApplied = tax.OssApplied,
            CustomerCountry = tax.CustomerCountry,
            TaxCountry = tax.TaxCountry,
            VatRatePercent = tax.VatRatePercent,
            TaxabilityReasons = tax.TaxabilityReasons,
            CustomerVatIdVerification = tax.CustomerVatIdVerification,
            TaxReviewReason = tax.TaxReviewReason,
            // Every invoice goes through SDI (Italian customers: e-invoice; foreign customers: data transmission,
            // Italian tax rules). Without a provider it is issued by hand: never "sent" without an answer.
            SdiStatus = sdiProvider.IsConfigured && !sdiProvider.RequiresPlatformInvoiceXml && tax.TaxReviewReason is null
                ? PlatformInvoiceSdiStatuses.Pending
                : PlatformInvoiceSdiStatuses.ManualRequired,
            SdiStatusUpdatedAt = now,
            CreatedAt = now,
        };
        var preview = AgencyPilot.Matches(invoice, org);
        if (preview || flags?.IsEnabled(FeatureFlags.PlatformFiscalAutomation) == true)
        {
            platformInvoice.AutomationKind = "subscription";
            platformInvoice.SdiStatus = PlatformInvoiceSdiStatuses.Queued;
            var address = invoice.CustomerAddress;
            platformInvoice.RecipientSnapshot = JsonSerializer.Serialize(new PlatformBuyer(
                invoice.CustomerName, org.VatId, org.BillingFiscalCode, address?.Line1, null,
                address?.PostalCode, address?.City, address?.State, address?.Country ?? org.BillingCountry,
                org.BillingSdiRecipientCode, org.BillingPecEmail));
        }
        if (preview)
        {
            // Keep the buyer and Stripe Tax snapshot, but never allocate a fiscal number or enqueue a transmission.
            platformInvoice.AutomationKind = AgencyPilot.Preview;
            platformInvoice.SdiStatus = AgencyPilot.Preview;
            platformInvoice.SourceSnapshot = JsonSerializer.Serialize(new
            {
                ListAmount = invoice.Subtotal / 100m,
                Discount = invoice.Subtotal / 100m,
                Coupon = AgencyPilot.CouponId,
                invoice.PeriodStart,
                invoice.PeriodEnd,
                invoice.Currency,
                invoice.AmountPaid
            });
        }
        dbContext.PlatformInvoices.Add(platformInvoice);

        if (tax.TaxReviewReason is not null)
        {
            logger.LogWarning(
                "Platform invoice {StripeInvoiceId} of org {OrgId} recorded with tax review {TaxReviewReason} (treatment {VatTreatment})",
                invoice.Id,
                org.Id,
                tax.TaxReviewReason,
                tax.VatTreatment);
        }

        if (!sdiProvider.IsConfigured && platformInvoice.AutomationKind is null)
        {
            logger.LogWarning(
                "No SDI provider configured: e-invoice of platform invoice {StripeInvoiceId} (org {OrgId}) must be issued manually",
                invoice.Id,
                org.Id);
        }

        return platformInvoice;
    }

    public async Task SubmitToSdiAsync(Guid platformInvoiceId, CancellationToken cancellationToken = default)
    {
        if (!sdiProvider.IsConfigured || sdiProvider.RequiresPlatformInvoiceXml)
            return;

        await using var transaction = await LockInvoiceAsync(platformInvoiceId, cancellationToken);
        var invoice = await FindInvoiceAsync(platformInvoiceId, cancellationToken);
        if (invoice is not { AutomationKind: null, SdiStatus: PlatformInvoiceSdiStatuses.Pending, TaxReviewReason: null, SdiTransmissionId: null })
            return;

        await SubmitAsync(invoice, null, cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(CancellationToken.None);
    }

    public async Task<SdiStatusResult?> GetSdiStatusAsync(Guid platformInvoiceId, CancellationToken cancellationToken = default)
    {
        if (SdiProviderName is null)
            throw new DomainConflictException("platform_invoice_sdi_unavailable", "PlatformInvoiceSdiUnavailable");

        // AdminOnly. Never let the client choose the provider reference, or look up a manual accounting reference.
        var invoice = await dbContext.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(i => i.Id == platformInvoiceId)
            .Select(i => new { i.AutomationKind, i.SdiStatus, i.SdiTransmissionId })
            .SingleOrDefaultAsync(cancellationToken) ?? throw InvoiceNotFound(platformInvoiceId);
        if (invoice.AutomationKind is not null || invoice.SdiStatus != PlatformInvoiceSdiStatuses.Submitted || string.IsNullOrWhiteSpace(invoice.SdiTransmissionId))
            throw new DomainConflictException("platform_invoice_sdi_not_submitted", "PlatformInvoiceSdiNotSubmitted");

        try
        {
            var result = await sdiProvider.GetStatusAsync(invoice.SdiTransmissionId, cancellationToken);
            // The provider text can contain fiscal identifiers. Only a five-digit SDI rejection code may leave here.
            var code = result.Status == SdiOutcomeKind.Rejected && result.ErrorCode is { Length: 5 } value && value.All(char.IsAsciiDigit)
                ? value
                : null;
            return new SdiStatusResult(result.Status, code);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("SDI status unavailable for platform invoice {PlatformInvoiceId} ({Error})", platformInvoiceId, ex.GetType().Name);
            return null;
        }
    }

    public async Task<PlatformInvoice> SubmitXmlAsync(Guid platformInvoiceId, string xml, CancellationToken cancellationToken = default)
    {
        if (flags?.IsEnabled(FeatureFlags.PlatformFiscalAutomation) == true || LegacyIssuerVat is not { } issuerVat)
            throw new DomainConflictException("platform_invoice_sdi_unavailable", "PlatformInvoiceSdiUnavailable");

        await using var transaction = await LockInvoiceAsync(platformInvoiceId, cancellationToken);
        var invoice = await GetOpenInvoiceAsync(platformInvoiceId, cancellationToken);
        if (invoice.TaxReviewReason is not null || invoice.OssApplied || invoice.TotalAmount <= 0
            || invoice.TotalAmount != invoice.AmountExVat + invoice.VatAmount
            || (invoice.VatRatePercent is { } rate && Math.Abs(decimal.Round(invoice.AmountExVat * rate / 100, 2, MidpointRounding.AwayFromZero) - invoice.VatAmount) > 0.01m))
            throw new DomainConflictException("platform_invoice_sdi_tax_review", "PlatformInvoiceSdiTaxReview");

        var document = PlatformInvoiceXml.Validate(invoice, issuerVat, xml);
        await SubmitAsync(invoice, document, cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(CancellationToken.None);

        return invoice;
    }

    private async Task SubmitAsync(PlatformInvoice invoice, SdiDocumentSubmission? document, CancellationToken cancellationToken)
    {
        // Once submission starts, let the bounded provider call and its write finish even if the client disconnects.
        cancellationToken.ThrowIfCancellationRequested();
        SdiSubmissionResult result;
        try
        {
            result = document is null
                ? await sdiProvider.SubmitAsync(invoice, invoice.Org, CancellationToken.None)
                : await sdiProvider.PlatformChannel().SubmitDocumentAsync(document, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                "SDI provider {Provider} failed for platform invoice {PlatformInvoiceId} (org {OrgId}, {Error})",
                sdiProvider.Name,
                invoice.Id,
                invoice.OrgId,
                ex.GetType().Name);
            result = SdiSubmissionResult.Failure($"provider_error: {ex.GetType().Name}");
        }

        var accepted = result.Accepted && !string.IsNullOrWhiteSpace(result.TransmissionId) && result.TransmissionId.Length <= 255;
        invoice.SdiStatus = accepted ? PlatformInvoiceSdiStatuses.Submitted : PlatformInvoiceSdiStatuses.Failed;
        invoice.SdiTransmissionId = accepted ? result.TransmissionId : null;
        invoice.SdiError = accepted ? null : Truncate(result.Error ?? SdiSubmissionErrors.ProviderError, 500);
        invoice.SdiStatusUpdatedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(CancellationToken.None);

        logger.LogInformation(
            "Platform invoice {PlatformInvoiceId} (org {OrgId}) SDI status {SdiStatus} via {Provider}",
            invoice.Id,
            invoice.OrgId,
            invoice.SdiStatus,
            sdiProvider.Name);
    }

    public async Task<PlatformInvoiceCounts> CountAsync(PlatformInvoiceFilter filter, CancellationToken cancellationToken = default)
    {
        var states = await Filtered(filter)
            .GroupBy(PlatformInvoiceStates.Of)
            .Select(g => new { State = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.State, g => g.Count, cancellationToken);
        return new(states.Values.Sum(), states);
    }

    public Task<IReadOnlyDictionary<string, string>> ActorNamesAsync(
        IEnumerable<PlatformInvoice> invoices, CancellationToken cancellationToken = default) =>
        dbContext.StaffNamesAsync(invoices.SelectMany(PlatformInvoiceHistory.Read).Select(e => e.Actor), cancellationToken);

    private IQueryable<PlatformInvoice> Filtered(PlatformInvoiceFilter filter)
    {
        var query = dbContext.PlatformInvoices
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Include(i => i.Org)
            .AsQueryable();
        if (filter.TaxReviewOnly == true)
            query = query.Where(i => i.TaxReviewReason != null);
        if (!string.IsNullOrWhiteSpace(filter.Origin))
            query = query.FromOrigin(filter.Origin);
        if (filter.OrgId is { } id)
            query = query.Where(i => i.OrgId == id);
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim().ToLowerInvariant();
            query = query.Where(i =>
                i.Org.Name.ToLower().Contains(term)
                || (i.StripeInvoiceId != null && i.StripeInvoiceId.ToLower().Contains(term))
                || (i.FiscalNumber != null && i.FiscalNumber.ToLower().Contains(term))
                || (i.StripeInvoiceNumber != null && i.StripeInvoiceNumber.ToLower().Contains(term)));
        }

        return query;
    }

    public async Task<PlatformInvoicePage> ListAsync(
        string? sdiStatus,
        bool? taxReviewOnly,
        int page,
        int pageSize,
        Guid? orgId,
        string? search,
        CancellationToken cancellationToken = default,
        string? origin = null,
        string? state = null)
    {
        var query = Filtered(new PlatformInvoiceFilter(orgId, search, origin, taxReviewOnly)).In(state);
        if (!string.IsNullOrWhiteSpace(sdiStatus))
            query = query.Where(i => i.SdiStatus == sdiStatus);

        var total = await query.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total)
            return new PlatformInvoicePage([], total);

        var items = await query
            .OrderByDescending(i => i.CreatedAt)
            .ThenBy(i => i.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        return new PlatformInvoicePage(items, total);
    }

    public async Task<PlatformInvoice> MarkSdiIssuedManuallyAsync(
        Guid platformInvoiceId,
        string reference,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await LockInvoiceAsync(platformInvoiceId, cancellationToken);
        var invoice = await GetOpenInvoiceAsync(platformInvoiceId, cancellationToken);

        PlatformInvoiceHistory.Append(invoice, "external", null, DateTime.UtcNow);
        invoice.SdiStatus = PlatformInvoiceSdiStatuses.ManualIssued;
        invoice.SdiTransmissionId = reference.Trim();
        invoice.SdiError = null;
        invoice.SdiStatusUpdatedAt = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Platform invoice {PlatformInvoiceId} (org {OrgId}) e-invoice declared issued manually",
            invoice.Id,
            invoice.OrgId);
        return invoice;
    }

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockInvoiceAsync(Guid id, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(dbContext, ct, (PostgresAdvisoryLocks.Scope.PlatformFiscalInvoice, id.ToString("N")));

    private Task<PlatformInvoice?> FindInvoiceAsync(Guid id, CancellationToken ct)
    {
        // The Stripe handler can still track the row it inserted before acquiring the lock. Read the committed state.
        if (dbContext.PlatformInvoices.Local.FindEntry(id) is { } tracked)
            tracked.State = EntityState.Detached;

        // Only the AdminOnly queue and the Stripe system job read across tenants here.
        return dbContext.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Include(i => i.Org)
            .SingleOrDefaultAsync(i => i.Id == id, ct);
    }

    private async Task<PlatformInvoice> GetOpenInvoiceAsync(Guid id, CancellationToken ct)
    {
        var invoice = await FindInvoiceAsync(id, ct) ?? throw InvoiceNotFound(id);

        // The automation owns its immutable revisions, even after a rejection or when the feature is later disabled.
        if (invoice.AutomationKind is not null || invoice.SdiTransmissionId is not null
            || invoice.SdiStatus is not (PlatformInvoiceSdiStatuses.ManualRequired or PlatformInvoiceSdiStatuses.Pending or PlatformInvoiceSdiStatuses.Failed))
            throw new DomainConflictException(SdiAlreadyIssuedCode, SdiAlreadyIssuedMessageKey);

        return invoice;
    }

    private static NotFoundException InvoiceNotFound(Guid id) => new($"Platform invoice {id} not found")
    {
        Code = "platform_invoice_not_found",
        MessageKey = "PlatformInvoiceNotFound",
    };

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
