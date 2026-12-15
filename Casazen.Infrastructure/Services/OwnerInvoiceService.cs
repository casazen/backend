using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using DocumentKind = Casazen.Core.Entities.Enums.FiscalDocumentKind;
using RuleDocumentKind = Casazen.Core.Options.FiscalDocumentKind;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IOwnerInvoiceService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>The lines are the version's.</b> They are made from the ledger lines of the owner and month posted up to the cut-off of the version (a reversal
/// and the line it reverses cancel out), grouped: the commission of each property; one recharge for each flat fee of a stay, each cleaning request recharged at its cost with its
/// reference (E14/F01/US02/T01), each approved charge, the card fees of each property passed on by the mandate and the commissions of each portal the agency holds the account
/// of (⚖ I10, I11); one expense advanced for each expense of the owner (art. 15, outside the VAT). The VAT of each line comes from the rule of the last day of the month by
/// line type, except the recharge of a cleaning whose company's VAT the agency stated (FIX/BE-CLEANING-VAT, <see cref="CleaningVatRules.RechargeVatOf"/>): «Sì» carries the
/// company's rate contained in the gross of the ledger (never added on top, never posted to the ledger again), «No» carries none; «Non lo so» is the rule's, as before.</item>
/// <item><b>The VAT of the mandate (⚖ R4)</b> uses the ownership terms recorded on the posting, otherwise the general mandate at month end.</item>
/// <item><b>The issue</b> makes the lines again from the version and refuses a draft whose money is no longer the version's (409 <c>document_draft_outdated</c>);
/// then the issue of the fiscal documents numbers it and posts its VAT on top to the ledger, once.</item>
/// <item><b>Logs</b> carry ids, codes and counts: never a value of the owner or an amount.</item>
/// </list>
/// </remarks>
public sealed class OwnerInvoiceService(
    AppDbContext db,
    IFiscalDocumentService documents,
    IDocumentIssuerService issuers,
    IFiscalTaxRuleResolver taxRules,
    IPortalAccountHolderResolver holders,
    IDocumentTexts texts,
    TimeProvider time,
    ILogger<OwnerInvoiceService> logger,
    IFeatureFlags? featureFlags = null) : IOwnerInvoiceService
{
    public const int MaxListRows = 1000;

    private const string LineLanguage = DocumentLanguages.Italian;

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public async Task<FiscalDocument> CreateDraftAsync(Guid orgId, Guid versionId, string? userId, CancellationToken ct = default)
    {
        var version = await db.OwnerStatementVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId && v.OrgId == orgId, ct)
            ?? throw VersionNotFound(versionId);
        if (version.Status == OwnerStatementVersionStatus.Superseded)
            throw new DomainConflictException(OwnerInvoiceErrors.VersionSuperseded, "OwnerInvoiceVersionSuperseded");

        var profile = await IssuerOfOwnerAsync(orgId, version.PropertyOwnerId, await RequireIssuerAsync(orgId, ct), ct);
        var composition = await ComposeAsync(version, profile, ct);
        var (draft, created) = await SaveDraftAsync(version, composition, userId, ct);
        logger.LogInformation(
            "Owner invoice draft {DocumentId} of owner {OwnerId} for {Year}-{Month} {Action} from version {VersionId}",
            draft.Id, version.PropertyOwnerId, version.PeriodYear, version.PeriodMonth, created ? "made" : "made again", version.Id);
        return draft;
    }

    public async Task<FiscalDocument> IssueAsync(Guid orgId, Guid documentId, bool confirm, string? userId, CancellationToken ct = default)
    {
        if (!confirm)
            throw new DomainRuleException(FiscalDocumentErrors.ConfirmationRequired, "FiscalDocumentConfirmationRequired");

        var draft = await db.FiscalDocuments.AsNoTracking()
            .Include(d => d.Lines)
            .FirstOrDefaultAsync(d => d.Id == documentId && d.OrgId == orgId && d.Purpose == FiscalDocumentPurpose.OwnerInvoice && d.Kind != DocumentKind.CreditNote, ct)
            ?? throw DocumentNotFound(documentId);
        if (draft.Status != FiscalDocumentStatus.Draft)
            throw new DomainRuleException(FiscalDocumentErrors.NotDraft, "FiscalDocumentNotDraft");

        // The draft is issued only while it is still what its version says: the version not superseded, and the lines, the rates and the recipient those the
        // version, the mandate, the holders and the rule give today. Otherwise the host confirmed other amounts: the draft is made again first.
        var version = draft.OwnerStatementVersionId is { } versionId
            ? await db.OwnerStatementVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId && v.OrgId == orgId, ct)
            : null;
        if (version is null || version.Status == OwnerStatementVersionStatus.Superseded)
            throw new DomainConflictException(FiscalDocumentErrors.DraftOutdated, "FiscalDocumentDraftOutdated");

        var profile = await IssuerOfOwnerAsync(orgId, version.PropertyOwnerId, await RequireIssuerAsync(orgId, ct), ct);
        var fresh = await ComposeAsync(version, profile, ct);
        if (!IsTheSameDraft(draft, fresh))
            throw new DomainConflictException(FiscalDocumentErrors.DraftOutdated, "FiscalDocumentDraftOutdated");

        return await documents.IssueOwnerInvoiceAsync(draft.Id, fresh.VatToPost, userId, ct);
    }

    public async Task<FiscalDocument> CreateCreditNoteAsync(
        Guid orgId,
        Guid documentId,
        decimal? amount,
        string reason,
        bool confirm,
        string? userId,
        CancellationToken ct = default)
    {
        if (!confirm)
            throw new DomainRuleException(FiscalDocumentErrors.ConfirmationRequired, "FiscalDocumentConfirmationRequired");

        // The document is an owner invoice of this org (the web layer decided who may call: the whole organization with agency.statement.manage); the credit note
        // gives the VAT back to the owner ledger in its own transaction.
        await RequireOwnerInvoiceOfAsync(orgId, documentId, ct);
        var note = await documents.CreateOwnerInvoiceCreditNoteAsync(documentId, amount, reason, confirm, userId, ct);
        logger.LogInformation("Credit note {CreditNoteId} of owner invoice {DocumentId} issued by {UserId}", note.Id, documentId, userId);
        return note;
    }

    public async Task DiscardDraftAsync(Guid orgId, Guid documentId, CancellationToken ct = default)
    {
        await RequireOwnerInvoiceOfAsync(orgId, documentId, ct);
        await documents.DiscardOwnerInvoiceDraftAsync(documentId, ct);
    }

    public async Task<FiscalDocument> GetAsync(Guid orgId, Guid documentId, CancellationToken ct = default)
    {
        return await db.FiscalDocuments.AsNoTracking()
                .Include(d => d.Lines)
                .FirstOrDefaultAsync(d => d.Id == documentId && d.OrgId == orgId && d.Purpose == FiscalDocumentPurpose.OwnerInvoice, ct)
            ?? throw DocumentNotFound(documentId);
    }

    public async Task<IReadOnlyList<OwnerInvoiceRow>> ListAsync(Guid orgId, OwnerInvoiceCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        var query = db.FiscalDocuments.AsNoTracking()
            .Where(d => d.OrgId == orgId && d.Purpose == FiscalDocumentPurpose.OwnerInvoice && d.Kind != DocumentKind.CreditNote
                && d.Status != FiscalDocumentStatus.Discarded && d.RecipientOwnerId != null);
        if (criteria.Year is { } year && criteria.Month is { } month)
            query = query.Where(d => d.PeriodYear == year && d.PeriodMonth == month);
        if (criteria.OwnerId is { } ownerId)
            query = query.Where(d => d.RecipientOwnerId == ownerId);

        var invoices = await query
            .OrderByDescending(d => d.PeriodYear)
            .ThenByDescending(d => d.PeriodMonth)
            .ThenByDescending(d => d.CreatedAt)
            .Take(MaxListRows)
            .ToListAsync(ct);
        var settlements = await OwnerInvoiceSettlementReader.ReadAsync(db, invoices, ct);

        return invoices
            .OrderByDescending(d => d.PeriodYear)
            .ThenByDescending(d => d.PeriodMonth)
            .ThenBy(d => d.RecipientName, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new OwnerInvoiceRow(
                d.Id,
                d.RecipientOwnerId!.Value,
                d.RecipientName,
                d.PeriodYear ?? 0,
                d.PeriodMonth ?? 0,
                d.OwnerStatementVersionId,
                d.Number,
                d.IssueDate,
                d.Status,
                d.Kind,
                d.TaxableBase,
                d.VatAmount,
                d.StampDuty,
                d.Total,
                d.Currency,
                d.CreditedInFull,
                settlements.GetValueOrDefault(d.Id)))
            .ToList();
    }

    public async Task<OwnerInvoiceGeneration> CreateDraftsForPeriodAsync(Guid orgId, int year, int month, string? userId, CancellationToken ct = default)
    {
        if (year is < 2000 or > 2100 || month is < 1 or > 12)
            throw new DomainRuleException(OwnerAccountingErrors.PeriodInvalid, "OwnerPeriodInvalid");

        var profile = await RequireIssuerAsync(orgId, ct);
        RuleOf(profile, new DateOnly(year, month, 1).AddMonths(1).AddDays(-1));

        var versions = await db.OwnerStatementVersions.AsNoTracking()
            .Where(v => v.OrgId == orgId && v.PeriodYear == year && v.PeriodMonth == month && v.Status != OwnerStatementVersionStatus.Superseded)
            .ToListAsync(ct);
        var current = versions
            .GroupBy(v => v.PropertyOwnerId)
            .Select(g => g.MaxBy(v => v.VersionNumber)!)
            .OrderBy(v => v.PropertyOwnerId)
            .ToList();

        int created = 0, updated = 0, alreadyIssued = 0, nothing = 0;
        var failed = new List<OwnerInvoiceFailure>();
        foreach (var version in current)
        {
            var live = await LiveInvoiceAsync(orgId, version.PropertyOwnerId, year, month, tracked: false, ct);
            if (live is { Status: FiscalDocumentStatus.Issued })
            {
                alreadyIssued++;
                continue;
            }

            try
            {
                var composition = await ComposeAsync(version, await IssuerOfOwnerAsync(orgId, version.PropertyOwnerId, profile, ct), ct);
                var (_, made) = await SaveDraftAsync(version, composition, userId, ct);
                if (made)
                    created++;
                else
                    updated++;
            }
            catch (DomainRuleException ex) when (ex.Code == OwnerInvoiceErrors.NothingToInvoice)
            {
                nothing++;
            }
            catch (DomainException ex)
            {
                db.ChangeTracker.Clear();
                failed.Add(new OwnerInvoiceFailure(version.PropertyOwnerId, ex.Code));
            }
        }

        logger.LogInformation(
            "Owner invoice drafts of org {OrgId} for {Year}-{Month} by {UserId}: {Owners} owners, {Created} made, {Updated} made again, {Issued} issued already, {Nothing} with nothing to invoice, {Failed} failed",
            orgId, year, month, userId, current.Count, created, updated, alreadyIssued, nothing, failed.Count);
        return new OwnerInvoiceGeneration(year, month, current.Count, created, updated, alreadyIssued, nothing, failed);
    }

    /// <summary>What a draft is made of: the rule and the kind, the amounts with the lines, the recipient and the VAT the issue posts to the ledger.</summary>
    private sealed record Composition(FiscalTaxRule Rule, DocumentKind Kind, FiscalDocumentAmounts Amounts, Recipient Recipient, decimal VatToPost, Guid? AdditionalIssuerId);

    private sealed record Recipient(
        InvoiceRecipientKind Kind,
        string Name,
        string? FiscalCode,
        string? VatNumber,
        string? Street,
        string? Civic,
        string? PostalCode,
        string? City,
        string? Province,
        string? Country);

    /// <summary>
    /// A line before its VAT: what it is, where it goes in the invoice, its description and its amount as the ledger has it, and the VAT it carries instead of the rule's
    /// (<see cref="CleaningVatRules.RechargeVatOf"/>: the recharge of a cleaning whose company's VAT the agency stated), <c>null</c> for the rule's.
    /// </summary>
    private sealed record InvoiceLine(FiscalLineType Type, int Order, string Description, decimal Amount, CleaningRechargeVat? Vat = null, bool? IncludesVat = null);

    private sealed record LineFacts(IReadOnlyDictionary<Guid, string> Properties, IReadOnlyDictionary<Guid, StayFacts> Stays);

    private sealed record StayFacts(BookingSource Source, string BookingCode, DateTime CheckOut, string? ChannelLabel);

    private async Task<Composition> ComposeAsync(OwnerStatementVersion version, OrgFiscalIssuerProfile profile, CancellationToken ct)
    {
        var first = new DateOnly(version.PeriodYear, version.PeriodMonth, 1);
        var last = first.AddMonths(1).AddDays(-1);
        var rule = RuleOf(profile, last);
        var kind = rule.DocumentKind == RuleDocumentKind.Receipt ? DocumentKind.Receipt : DocumentKind.Invoice;

        var entries = await db.OwnerLedgerEntries.AsNoTracking()
            .Where(e => e.OrgId == version.OrgId && e.PropertyOwnerId == version.PropertyOwnerId && e.PeriodYear == version.PeriodYear
                && e.PeriodMonth == version.PeriodMonth && e.PostedAt <= version.CutoffAt)
            .ToListAsync(ct);
        var facts = await LineFactsAsync(version.OrgId, entries, ct);
        var holderMap = await holders.ForOrgAsync(version.OrgId, ct);

        // FIX/BE-CLEANING-VAT: the VAT of the cleaning companies the agency stated, read once for the cleaning requests of the version (a staff cleaning has none).
        var cleanings = entries
            .Where(e => e.SourceType == OwnerLedgerSourceType.CleaningRequest && e.SourceId is not null)
            .Select(e => e.SourceId!.Value)
            .Distinct()
            .ToList();
        var stated = await CleaningSupplierVatReader.ReadAsync(db, version.OrgId, cleanings, ct);
        // ⚖ R4: «+ IVA» (the default) adds the VAT to the amounts of the ledger; «IVA inclusa» takes it out of them.
        var mandates = await db.OwnerMandates.AsNoTracking()
            .Where(m => m.OrgId == version.OrgId && m.PropertyOwnerId == version.PropertyOwnerId)
            .ToListAsync(ct);
        var mandate = OwnerMandateRules.InForce(mandates, version.PropertyOwnerId, null, last);
        var includesVat = mandate?.CommissionIncludesVat ?? false;

        var lines = LinesOf(
            entries,
            mandates.Where(m => m.PropertyOwnershipId is not null).ToDictionary(m => m.Id),
            facts,
            holderMap,
            FiscalDocumentPdfs.PeriodLabel(version.PeriodYear, version.PeriodMonth),
            request => request is { } id ? CleaningVatRules.RechargeVatOf(stated.GetValueOrDefault(id), rule) : null);
        if (lines.Count == 0)
            throw new DomainRuleException(OwnerInvoiceErrors.NothingToInvoice, "OwnerInvoiceNothingToInvoice");

        // The VAT of each line: the rule's for its type, or the one a stated cleaning carries. A cleaning whose company applied VAT contains it in the gross of the ledger: with
        // «+ IVA» its VAT is taken out of it while the VAT of the other lines is added (FIX/BE-CLEANING-VAT); with «IVA inclusa» every line contains its VAT anyway.
        var ordered = lines.OrderBy(l => l.Order).ThenBy(l => l.Description, StringComparer.Ordinal).ToList();
        var rates = ordered.Select(l => l.Vat is { } own ? new FiscalLineRate(own.Percent, own.NatureCode) : rule.RateOf(l.Type)).ToList();
        var contained = ordered.Select(l => l.Vat is { Contained: true } || (l.IncludesVat ?? includesVat)).ToArray();
        var amounts = contained.All(value => value)
            ? FiscalDocumentTotals.FromGross(
                ordered.Select((l, i) => new FiscalDocumentGrossLine(l.Description, 1m, l.Amount, rates[i].Percent, rates[i].NatureCode, l.Type)).ToList(),
                rule.StampDuty)
            : contained.Any(value => value)
                ? FiscalDocumentTotals.FromNetAndGross(
                    ordered.Select((l, i) => new FiscalDocumentLedgerLine(l.Description, 1m, l.Amount, rates[i].Percent, rates[i].NatureCode, l.Type, contained[i])).ToList(),
                    rule.StampDuty)
                : FiscalDocumentTotals.FromNet(
                    ordered.Select((l, i) => new FiscalDocumentNetLine(l.Description, 1m, l.Amount, rates[i].Percent, rates[i].NatureCode, l.Type)).ToList(),
                    rule.StampDuty);

        var recipient = await RecipientAsync(version.OrgId, version.PropertyOwnerId, last, ct);
        var missing = MissingRecipientData(recipient, FiscalDocumentService.NeedsOnlyTheName(rule, kind));
        if (missing.Count > 0)
        {
            throw new DomainRuleException(FiscalDocumentErrors.InvoiceDataMissing, "FiscalDocumentInvoiceDataMissing")
            {
                Extensions = new Dictionary<string, object?> { ["fields"] = missing },
            };
        }

        // The VAT the issue posts to the ledger on top of its amounts: the VAT of the lines that did not contain theirs. The VAT of a cleaning whose company applied it is in
        // the gross of its ledger line already, never charged twice.
        var containedVat = amounts.Lines.Where((line, i) => contained[i]).Sum(line => line.VatAmount ?? 0m);
        return new Composition(rule, kind, amounts, recipient, amounts.VatAmount - containedVat, profile.IsAdditionalEntity ? profile.Id : null);
    }

    /// <summary>
    /// The lines of the invoice from the ledger lines of the version (see the remarks of the class): only what nets to an amount the agency charges. <paramref name="cleaningVat"/>
    /// gives the VAT a cleaning request's recharge carries instead of the rule's (<c>null</c>: the rule's).
    /// </summary>
    private List<InvoiceLine> LinesOf(
        IReadOnlyList<OwnerLedgerEntry> entries,
        IReadOnlyDictionary<Guid, OwnerMandate> specificMandates,
        LineFacts facts,
        PortalAccountHolders holderMap,
        string period,
        Func<Guid?, CleaningRechargeVat?> cleaningVat)
    {
        var lines = new List<InvoiceLine>();

        bool? PostedVat(OwnerLedgerEntry entry)
        {
            if (entry.SourceDocumentId is not { } id)
                return null;
            if (!specificMandates.TryGetValue(id, out var terms) || terms.PropertyOwnershipId != entry.PropertyOwnershipId)
                throw new DomainConflictException(FiscalDocumentErrors.DraftOutdated, "FiscalDocumentDraftOutdated");
            return terms.CommissionIncludesVat;
        }

        foreach (var group in entries.Where(e => e.EntryType == OwnerLedgerEntryType.AgencyCommission).GroupBy(e => (e.PropertyId, IncludesVat: PostedVat(e))))
            Add(FiscalLineType.Commission, 0, Text("OwnerInvoiceLineCommission", PropertyName(group.Key.PropertyId), period), group, includesVat: group.Key.IncludesVat);

        foreach (var group in entries
                     .Where(e => e.EntryType == OwnerLedgerEntryType.OwnerCharge && e.SourceType == OwnerLedgerSourceType.MandateFlatFee)
                     .GroupBy(e => (e.SourceId, e.SourceReference, e.PropertyId, IncludesVat: PostedVat(e))))
        {
            var kind = group.Key.SourceReference == OwnerLedgerFlatFees.Linen ? Text("OwnerInvoiceFlatFeeLinen") : Text("OwnerInvoiceFlatFeeCleaning");
            Add(FiscalLineType.Recharge, 1, Dashed(kind, PropertyName(group.Key.PropertyId), StayLabel(group.Key.SourceId)), group, includesVat: group.Key.IncludesVat);
        }

        // The cleanings of the agency's company or staff recharged at their cost (E14/F01/US02/T01, ⚖ I13), which the mandate on the actual cost posts instead of the flat fee of the
        // stay: a recharge for each cleaning request, with its reference (and the invoice of the supplier, when the model links one). A request changed after it was posted is its
        // reversal and a new line of the same request: one line, the net of them. Its VAT follows the company's when the agency stated it (FIX/BE-CLEANING-VAT).
        foreach (var group in entries
                     .Where(e => e.EntryType == OwnerLedgerEntryType.OwnerCharge && e.SourceType == OwnerLedgerSourceType.CleaningRequest)
                     .GroupBy(e => (e.SourceId, e.SourceReference, e.PropertyId, IncludesVat: PostedVat(e))))
        {
            var reference = group.Key.SourceReference ?? string.Empty;
            var supplierInvoice = group.Select(e => e.AttachmentReference).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))?.Trim();
            var request = supplierInvoice is null
                ? Text("OwnerInvoiceCleaningRequest", reference, DayOf(group))
                : Text("OwnerInvoiceCleaningRequestWithInvoice", reference, DayOf(group), supplierInvoice);
            Add(FiscalLineType.Recharge, 1, Dashed(Text("OwnerInvoiceCleaningRecharge"), PropertyName(group.Key.PropertyId), request), group, cleaningVat(group.Key.SourceId), group.Key.IncludesVat);
        }

        foreach (var group in entries
                     .Where(e => e.EntryType == OwnerLedgerEntryType.OwnerCharge && e.SourceType != OwnerLedgerSourceType.MandateFlatFee
                         && e.SourceType != OwnerLedgerSourceType.CleaningRequest)
                     .GroupBy(e => (e.SourceType, e.SourceId, e.PropertyId)))
        {
            // A monthly percent charge or a fixed revenue with its VAT was debited with the VAT inside, at the rate it was configured with.
            var vat = ContainedVatOf(group);
            var description = group.Key.SourceType == OwnerLedgerSourceType.PercentCharge
                ? $"{DescriptionOf(group)} - {PropertyName(group.Key.PropertyId).ToUpperInvariant()}"
                : Dashed(DescriptionOf(group), PropertyName(group.Key.PropertyId), DayOf(group));
            Add(FiscalLineType.Recharge, 2, description, group, vat);
        }

        // The card fees the mandate passes to the owner: a cost the agency bears in its own name, recharged with the VAT of a recharge, one line per property.
        foreach (var group in entries
                     .Where(e => e.EntryType == OwnerLedgerEntryType.OwnerExpense && e.SourceType == OwnerLedgerSourceType.Payment)
                     .GroupBy(e => (e.PropertyId, IncludesVat: PostedVat(e))))
        {
            Add(FiscalLineType.Recharge, 3, Text("OwnerInvoiceLineCardFees", PropertyName(group.Key.PropertyId), period), group, includesVat: group.Key.IncludesVat);
        }

        foreach (var group in entries
                     .Where(e => e.EntryType == OwnerLedgerEntryType.ChannelFee && e.PropertyId is not null && e.SourceId is { } stay && facts.Stays.ContainsKey(stay))
                     .Select(e => (Entry: e, Stay: facts.Stays[e.SourceId!.Value]))
                     .Where(x => holderMap.RechargesCommissionOf(x.Entry.PropertyId!.Value, x.Stay.Source))
                     .GroupBy(x => x.Stay.Source))
        {
            Add(FiscalLineType.Recharge, 4, Text("OwnerInvoiceLinePortalCommissions", ChannelLabel(group.Key), period), group.Select(x => x.Entry));
        }

        // The expenses the agency advanced in the name and on behalf of the owner (art. 15, outside the VAT): one line for each.
        foreach (var group in entries
                     .Where(e => e.EntryType == OwnerLedgerEntryType.OwnerExpense && e.SourceType != OwnerLedgerSourceType.Payment)
                     .GroupBy(e => (e.SourceType, e.SourceId, e.PropertyId)))
        {
            Add(FiscalLineType.AdvancedExpense, 5, Text("OwnerInvoiceLineExpense", DescriptionOf(group), PropertyName(group.Key.PropertyId), DayOf(group)), group);
        }

        return lines;

        void Add(FiscalLineType type, int order, string description, IEnumerable<OwnerLedgerEntry> group, CleaningRechargeVat? vat = null, bool? includesVat = null)
        {
            var amount = -group.Sum(e => e.Amount);
            if (amount > 0m)
                lines.Add(new InvoiceLine(type, order, Truncate(description, FiscalDocumentLine.DescriptionMaxLength), amount, vat, includesVat));
        }

        string PropertyName(Guid? propertyId) =>
            propertyId is { } id && facts.Properties.TryGetValue(id, out var name) ? name : string.Empty;

        string StayLabel(Guid? stayId) =>
            stayId is { } id && facts.Stays.TryGetValue(id, out var stay)
                ? Text("OwnerInvoiceStay", BookingCodes.Format(stay.BookingCode), DocumentLanguages.Day(DateOnly.FromDateTime(stay.CheckOut)))
                : string.Empty;

        string ChannelLabel(BookingSource source) => source switch
        {
            BookingSource.BookingCom => "Booking.com",
            BookingSource.Airbnb => "Airbnb",
            BookingSource.Expedia => "Expedia",
            BookingSource.Vrbo => "Vrbo",
            BookingSource.TripAdvisor => "Tripadvisor",
            BookingSource.Agoda => "Agoda",
            _ => Text("OwnerInvoiceOtherPortals"),
        };
    }

    private async Task<LineFacts> LineFactsAsync(Guid orgId, IReadOnlyList<OwnerLedgerEntry> entries, CancellationToken ct)
    {
        var propertyIds = entries.Where(e => e.PropertyId is not null).Select(e => e.PropertyId!.Value).Distinct().ToList();
        var properties = propertyIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Properties.AsNoTracking()
                .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
                .Where(p => p.OrgId == orgId && propertyIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        var stayIds = entries
            .Where(e => e.SourceId is not null && (e.EntryType == OwnerLedgerEntryType.ChannelFee || e.SourceType == OwnerLedgerSourceType.MandateFlatFee))
            .Select(e => e.SourceId!.Value)
            .Distinct()
            .ToList();
        var stays = stayIds.Count == 0
            ? new Dictionary<Guid, StayFacts>()
            : await db.Bookings.AsNoTracking()
                .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
                .Where(b => b.OrgId == orgId && stayIds.Contains(b.Id))
                .ToDictionaryAsync(b => b.Id, b => new StayFacts(b.Source, b.BookingCode, b.CheckOutDate, b.ChannelLabel), ct);

        return new LineFacts(properties, stays);
    }

    private async Task<Recipient> RecipientAsync(Guid orgId, Guid ownerId, DateOnly day, CancellationToken ct)
    {
        var owner = await db.PropertyOwners.AsNoTracking().FirstOrDefaultAsync(o => o.Id == ownerId && o.OrgId == orgId, ct)
            ?? throw new NotFoundException($"Owner {ownerId} was not found") { Code = OwnerFiscalErrors.OwnerNotFound, MessageKey = "OwnerNotFound" };
        var profile = await db.OwnerFiscalProfiles.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.PropertyOwnerId == ownerId && p.ValidFrom <= day && (p.ValidTo == null || p.ValidTo >= day))
            .OrderByDescending(p => p.ValidFrom)
            .FirstOrDefaultAsync(ct);

        var entity = profile?.EntityKind ?? owner.EntityKind ?? OwnerEntityKind.NaturalPerson;
        var name = Clean(profile?.LegalName) ?? Clean(owner.LegalName) ?? Clean($"{owner.FirstName} {owner.LastName}") ?? string.Empty;
        var country = Clean(owner.BillingCountry)?.ToUpperInvariant() ?? Clean(profile?.TaxResidenceCountry)?.ToUpperInvariant() ?? Clean(owner.TaxResidenceCountry)?.ToUpperInvariant();
        var province = Clean(owner.BillingProvince)?.ToUpperInvariant();
        return new Recipient(
            entity == OwnerEntityKind.LegalEntity ? InvoiceRecipientKind.Company : InvoiceRecipientKind.Guest,
            Truncate(name, FiscalDocument.RecipientNameMaxLength),
            Cut(Clean(profile?.FiscalCode) ?? Clean(owner.FiscalCode), FiscalDocument.RecipientFiscalCodeMaxLength),
            Cut(Clean(profile?.VatNumber) ?? Clean(owner.VatNumber), FiscalDocument.RecipientVatNumberMaxLength),
            Cut(Clean(owner.BillingStreet), FiscalDocument.RecipientAddressStreetMaxLength),
            Cut(Clean(owner.BillingCivic), FiscalDocument.RecipientAddressCivicMaxLength),
            Cut(Clean(owner.BillingPostalCode), FiscalDocument.RecipientPostalCodeMaxLength),
            Cut(Clean(owner.BillingCity), FiscalDocument.RecipientCityMaxLength),
            province is { Length: FiscalDocument.RecipientProvinceMaxLength } ? province : null,
            country is { Length: FiscalDocument.RecipientCountryCodeMaxLength } ? country : null);
    }

    private static List<string> MissingRecipientData(Recipient recipient, bool nameOnly)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(recipient.Name))
            missing.Add(InvoiceDataFields.Name);
        if (nameOnly)
            return missing;

        if (InvoiceDataFormats.MissingIdentification(recipient.Kind, recipient.Country, recipient.FiscalCode, recipient.VatNumber) is { } identification)
            missing.Add(identification);
        if (string.IsNullOrWhiteSpace(recipient.Street))
            missing.Add(InvoiceDataFields.AddressStreet);
        if (string.IsNullOrWhiteSpace(recipient.PostalCode))
            missing.Add(InvoiceDataFields.PostalCode);
        if (string.IsNullOrWhiteSpace(recipient.City))
            missing.Add(InvoiceDataFields.City);
        return missing;
    }

    private async Task<(FiscalDocument Draft, bool Created)> SaveDraftAsync(OwnerStatementVersion version, Composition composition, string? userId, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var existing = await LiveInvoiceAsync(version.OrgId, version.PropertyOwnerId, version.PeriodYear, version.PeriodMonth, tracked: true, ct);
            if (existing is { Status: FiscalDocumentStatus.Issued })
                throw new DomainConflictException(FiscalDocumentErrors.AlreadyIssued, "FiscalDocumentAlreadyIssued");

            var draft = existing ?? new FiscalDocument
            {
                Source = FiscalDocumentSource.CasaZen,
                Status = FiscalDocumentStatus.Draft,
                CreatedAt = UtcNow,
                CreatedByUserId = userId,
            };
            Apply(draft, version, composition);
            if (existing is null)
            {
                db.FiscalDocuments.Add(draft);
            }
            else
            {
                foreach (var line in draft.Lines)
                    db.FiscalDocumentLines.Add(line);
            }

            try
            {
                await db.SaveChangesAsync(ct);
                return (draft, existing is null);
            }
            catch (DbUpdateException ex) when (attempt == 0 && existing is null && OrgTeamAccess.IsUniqueViolation(ex, FiscalDocument.OwnerPeriodIndexName))
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private void Apply(FiscalDocument draft, OwnerStatementVersion version, Composition composition)
    {
        var first = new DateOnly(version.PeriodYear, version.PeriodMonth, 1);
        draft.OrgId = version.OrgId;
        draft.BookingId = null;
        draft.PropertyId = null;
        draft.Purpose = FiscalDocumentPurpose.OwnerInvoice;
        draft.RecipientOwnerId = version.PropertyOwnerId;
        draft.OwnerStatementVersionId = version.Id;
        draft.PeriodYear = version.PeriodYear;
        draft.PeriodMonth = version.PeriodMonth;
        draft.ServicePeriodFrom = first;
        draft.ServicePeriodTo = first.AddMonths(1).AddDays(-1);
        draft.RuleVersion = composition.Rule.Version;
        draft.IssuerProfileId = composition.AdditionalIssuerId;
        draft.Kind = composition.Kind;
        draft.Currency = StayCurrency.Normalize(version.Currency);
        draft.PaymentChannel = FiscalPaymentChannel.Unknown;
        draft.PaymentState = FiscalDocumentPaymentState.Unknown;

        var recipient = composition.Recipient;
        draft.RecipientKind = recipient.Kind;
        draft.RecipientName = recipient.Name;
        draft.RecipientFiscalCode = recipient.FiscalCode;
        draft.RecipientVatNumber = recipient.VatNumber;
        draft.RecipientAddressStreet = recipient.Street;
        draft.RecipientAddressCivic = recipient.Civic;
        draft.RecipientPostalCode = recipient.PostalCode;
        draft.RecipientCity = recipient.City;
        draft.RecipientProvince = recipient.Province;
        draft.RecipientCountryCode = recipient.Country;
        draft.RecipientSdiCode = null;
        draft.RecipientPec = null;

        foreach (var line in draft.Lines.ToList())
            db.FiscalDocumentLines.Remove(line);
        draft.Lines.Clear();
        FiscalDocumentService.ApplyAmounts(draft, composition.Amounts);
        draft.UpdatedAt = UtcNow;
    }

    /// <summary>
    /// The draft still is what the version gives today: the kind, the rule version, the currency, the totals, the recipient and every line (type, net, rate,
    /// nature, VAT). The descriptions are not compared: a renamed property does not change what the owner owes.
    /// </summary>
    private static bool IsTheSameDraft(FiscalDocument draft, Composition fresh)
    {
        var amounts = fresh.Amounts;
        var recipient = fresh.Recipient;
        if (draft.Kind != fresh.Kind
            || draft.IssuerProfileId != fresh.AdditionalIssuerId
            || !string.Equals(draft.RuleVersion, fresh.Rule.Version, StringComparison.Ordinal)
            || draft.TaxableBase != amounts.TaxableBase || draft.VatAmount != amounts.VatAmount || draft.StampDuty != amounts.StampDuty || draft.Total != amounts.Total
            || draft.RecipientKind != recipient.Kind
            || !Same(draft.RecipientName, recipient.Name) || !Same(draft.RecipientFiscalCode, recipient.FiscalCode) || !Same(draft.RecipientVatNumber, recipient.VatNumber)
            || !Same(draft.RecipientAddressStreet, recipient.Street) || !Same(draft.RecipientAddressCivic, recipient.Civic)
            || !Same(draft.RecipientPostalCode, recipient.PostalCode) || !Same(draft.RecipientCity, recipient.City)
            || !Same(draft.RecipientProvince, recipient.Province) || !Same(draft.RecipientCountryCode, recipient.Country))
        {
            return false;
        }

        var stored = draft.Lines.OrderBy(l => l.LineNumber).ToList();
        return stored.Count == amounts.Lines.Count
            && stored.Zip(amounts.Lines.OrderBy(l => l.LineNumber)).All(pair =>
                pair.First.LineType == pair.Second.LineType
                && pair.First.TotalPrice == pair.Second.TotalPrice
                && pair.First.VatRatePercent == pair.Second.VatRatePercent
                && Same(pair.First.VatNatureCode, pair.Second.NatureCode)
                && pair.First.VatAmount == pair.Second.VatAmount);

        static bool Same(string? a, string? b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);
    }

    private async Task<FiscalDocument?> LiveInvoiceAsync(Guid orgId, Guid ownerId, int year, int month, bool tracked, CancellationToken ct)
    {
        var query = db.FiscalDocuments.Include(d => d.Lines)
            .Where(d => d.OrgId == orgId && d.Purpose == FiscalDocumentPurpose.OwnerInvoice && d.RecipientOwnerId == ownerId && d.PeriodYear == year
                && d.PeriodMonth == month && d.Status != FiscalDocumentStatus.Discarded && d.Kind != DocumentKind.CreditNote && !d.CreditedInFull);
        return await (tracked ? query : query.AsNoTracking()).OrderByDescending(d => d.CreatedAt).FirstOrDefaultAsync(ct);
    }

    private FiscalTaxRule RuleOf(OrgFiscalIssuerProfile profile, DateOnly lastDay) =>
        taxRules.Resolve(profile.CountryCode, profile.DocumentRegime, profile.StayVatTreatment, profile.CleaningFeeTreatment, lastDay);

    /// <summary>The profile of the issuer, complete: 422 <c>issuer_profile_incomplete</c> (with the <c>fields</c>) otherwise, as for the documents of the guests.</summary>
    private async Task<OrgFiscalIssuerProfile> RequireIssuerAsync(Guid orgId, CancellationToken ct)
    {
        var profile = await db.OrgFiscalIssuerProfiles.AsNoTracking().OfOrganization(orgId).FirstOrDefaultAsync(ct);
        var settings = await issuers.GetSettingsAsync(orgId, ct);
        if (profile is null || settings.MissingFields.Count > 0)
        {
            throw new DomainRuleException(FiscalDocumentErrors.ProfileIncomplete, DocumentIssuerErrorCodes.MessageKeyOf(DocumentIssuerErrorCodes.ProfileIncomplete))
            {
                Extensions = new Dictionary<string, object?> { ["fields"] = settings.MissingFields },
            };
        }

        return profile;
    }

    /// <summary>
    /// The company that invoices this owner: another company of the organization chosen for the owner (a Swiss company invoicing the owners of its properties while the
    /// Italian one issues the payment slips), or the organization's own profile. It must be complete as the organization's must.
    /// </summary>
    private async Task<OrgFiscalIssuerProfile> IssuerOfOwnerAsync(Guid orgId, Guid ownerId, OrgFiscalIssuerProfile organization, CancellationToken ct)
    {
        if (featureFlags?.IsEnabled(FeatureFlags.OwnerSettlementRules) != true)
            return organization;

        var company = await AdditionalIssuers.OfOwnerAsync(db, orgId, ownerId, AdditionalIssuers.Use.OwnerInvoice, ct);
        if (company is null)
            return organization;

        var missing = OwnerIssuerProfileRules.MissingFields(company, RuleOf(company, DateOnly.FromDateTime(UtcNow)).FatturaPaRegimeCode);
        if (missing.Count > 0)
        {
            throw new DomainRuleException(FiscalDocumentErrors.ProfileIncomplete, DocumentIssuerErrorCodes.MessageKeyOf(DocumentIssuerErrorCodes.ProfileIncomplete))
            {
                Extensions = new Dictionary<string, object?> { ["fields"] = missing },
            };
        }

        return company;
    }

    /// <summary>The document is an owner invoice of the org, or its credit note: 404 <c>fiscal_document_not_found</c> otherwise (another org, a guest document), whatever its state.</summary>
    private async Task RequireOwnerInvoiceOfAsync(Guid orgId, Guid documentId, CancellationToken ct)
    {
        var found = await db.FiscalDocuments.AsNoTracking()
            .AnyAsync(d => d.Id == documentId && d.OrgId == orgId && d.Purpose == FiscalDocumentPurpose.OwnerInvoice, ct);
        if (!found)
            throw DocumentNotFound(documentId);
    }

    private string Text(string key, params object[] args) => texts.Get(key, LineLanguage, args);

    private static CleaningRechargeVat? ContainedVatOf(IEnumerable<OwnerLedgerEntry> group) =>
        group.Select(e => OwnerAccountingService.PercentChargeVatOf(e.RuleVersion)).FirstOrDefault(rate => rate is > 0m) is { } rate
            ? new CleaningRechargeVat(rate, null, Contained: true)
            : null;

    private static string Dashed(string first, string second, string third) => $"{first} - {second} - {third}";

    private static string DescriptionOf(IEnumerable<OwnerLedgerEntry> group) =>
        group.Select(e => e.Description).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))?.Trim() ?? string.Empty;

    private static string DayOf(IEnumerable<OwnerLedgerEntry> group) => DocumentLanguages.Day(group.Min(e => e.ServiceDate));

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Cut(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static NotFoundException VersionNotFound(Guid versionId) =>
        new($"Owner statement version {versionId} was not found") { Code = OwnerAccountingErrors.VersionNotFound, MessageKey = "OwnerStatementVersionNotFound" };

    private static NotFoundException DocumentNotFound(Guid documentId) =>
        new($"Fiscal document {documentId} was not found") { Code = FiscalDocumentErrors.NotFound, MessageKey = "FiscalDocumentNotFound" };
}
