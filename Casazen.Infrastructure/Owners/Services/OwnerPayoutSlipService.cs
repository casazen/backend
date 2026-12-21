using System.Globalization;
using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Documents;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The payment slip of a payout («distinta di pagamento»): the stays of the statement with the owner's share (and the tax withheld on each when the payout withheld
/// it), what was charged to the owner, and the totals down to the net paid. The issuer is the company the slip was numbered for.
/// </summary>
public sealed class OwnerPayoutSlipService(
    AppDbContext db,
    IPdfDocumentRenderer renderer,
    IDocumentTexts texts,
    DocumentLogoReader logos) : IOwnerPayoutSlipService
{
    private static readonly OwnerLedgerEntryType[] NotOnTheSlip =
    [
        OwnerLedgerEntryType.OwnerPayment, OwnerLedgerEntryType.Withholding, OwnerLedgerEntryType.ChannelFeeBorneByAgency, OwnerLedgerEntryType.AgencyPayment,
    ];

    public Task<OwnerPayoutSlipFile> RenderAsync(Guid orgId, Guid payoutId, string language, CancellationToken ct = default) =>
        RenderCoreAsync(orgId, payoutId, language, null, ct);

    public Task<OwnerPayoutSlipFile> RenderForOwnerAsync(OwnerStatementVersion publishedVersion, Guid payoutId, string language, CancellationToken ct = default) =>
        RenderCoreAsync(publishedVersion.OrgId, payoutId, language, publishedVersion, ct);

    private async Task<OwnerPayoutSlipFile> RenderCoreAsync(Guid orgId, Guid payoutId, string language, OwnerStatementVersion? portalVersion, CancellationToken ct)
    {
        language = DocumentLanguages.Normalize(language);
        var payouts = db.OwnerPayouts.AsNoTracking().Where(p => p.Id == payoutId && p.OrgId == orgId);
        if (portalVersion is not null)
        {
            payouts = payouts.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(p => portalVersion.PublishedAt != null
                && p.OwnerStatementVersionId == portalVersion.Id && p.PropertyOwnerId == portalVersion.PropertyOwnerId
                && p.Status == OwnerPayoutStatus.Confirmed && p.SlipNumber != null);
        }

        var payout = await payouts.FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Owner payout {payoutId} was not found") { Code = OwnerPayoutErrors.PayoutNotFound, MessageKey = "OwnerPayoutNotFound" };
        var version = portalVersion ?? await db.OwnerStatementVersions.AsNoTracking().FirstAsync(v => v.Id == payout.OwnerStatementVersionId && v.OrgId == orgId, ct);
        var owner = await db.PropertyOwners.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().FirstAsync(o => o.Id == payout.PropertyOwnerId && o.OrgId == orgId, ct);
        var org = await db.Orgs.AsNoTracking().FirstAsync(o => o.Id == orgId, ct);
        var profile = payout.SlipIssuerProfileId is { } issuerId
            ? await db.OrgFiscalIssuerProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().FirstOrDefaultAsync(p => p.Id == issuerId && p.OrgId == orgId, ct)
            : await db.OrgFiscalIssuerProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().OfOrganization(orgId).FirstOrDefaultAsync(ct);
        var issuer = FiscalIssuerSnapshot.From(profile, org);

        var entries = await db.OwnerLedgerEntries.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(e => e.OrgId == orgId && e.PropertyOwnerId == payout.PropertyOwnerId && e.PeriodYear == version.PeriodYear
                && e.PeriodMonth == version.PeriodMonth && e.PostedAt <= version.CutoffAt && !NotOnTheSlip.Contains(e.EntryType))
            .ToListAsync(ct);
        var rate = await db.TaxObligationEvidence.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(e => e.OrgId == orgId && e.OwnerPayoutId == payout.Id && e.ReversesEvidenceId == null)
            .Select(e => new { e.RatePercent, e.Rounding, e.FactsJson })
            .FirstOrDefaultAsync(ct);

        var stays = entries.Where(IsStayShare)
            .GroupBy(e => StayOf(e)!.Value)
            .ToList();
        var stayIds = stays.Select(g => g.Key).ToList();
        var bookings = await db.Bookings.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter, AppDbContext.SoftDeleteQueryFilter])
            .Where(b => b.OrgId == orgId && stayIds.Contains(b.Id))
            .Select(b => new { b.Id, b.CheckInDate, b.CheckOutDate, Guest = portalVersion != null ? b.BookingCode : b.Guest.OrgId == orgId ? b.Guest.FirstName + " " + b.Guest.LastName : "", Property = b.Property.OrgId == orgId ? b.Property.Name : "" })
            .ToDictionaryAsync(b => b.Id, ct);

        var currency = StayCurrency.Normalize(version.Currency);
        var facts = PayoutFactRules.FromJson(rate?.FactsJson);
        var taxes = new Dictionary<Guid, decimal>();
        if (payout.WithholdingAmount > 0m && rate?.RatePercent is { } percent && facts is not null)
        {
            foreach (var stay in facts.Stays.Where(s => s.InBase && s.BaseAmount != null))
            {
                var inEuro = PayoutFactRules.StayWithholding(stay.BaseAmount!.Value, percent, rate.Rounding);
                taxes[stay.BookingId] = Math.Round(inEuro * (facts.Fx?.Rate ?? 1m), 2, MidpointRounding.ToEven);
            }
        }

        // A legacy or aggregate tax decision may not have a reconcilable per-stay breakdown.
        var withholding = taxes.Count > 0 && taxes.Values.Sum() == payout.WithholdingAmount && taxes.Keys.All(stayIds.Contains);
        var stayRows = stays
            .Select(g =>
            {
                var booking = bookings.GetValueOrDefault(g.Key);
                var share = g.Sum(e => e.Amount);
                var tax = taxes.GetValueOrDefault(g.Key);
                return new StayRow(booking?.Guest.Trim() ?? string.Empty, booking?.CheckInDate, booking?.CheckOutDate, booking?.Property ?? string.Empty, share, tax);
            })
            .ToList();

        var start = new DateOnly(version.PeriodYear, version.PeriodMonth, 1);
        var end = start.AddMonths(1);
        var personalStays = await (
            from stay in db.OwnerStayRequests.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            join property in db.Properties.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter, AppDbContext.SoftDeleteQueryFilter])
                on new { stay.OrgId, Id = stay.PropertyId } equals new { property.OrgId, property.Id }
            where stay.OrgId == orgId && stay.PropertyOwnerId == owner.Id && stay.EndDate >= start && stay.EndDate < end
                && stay.DecidedAt != null && stay.DecidedAt <= version.CutoffAt
                && (stay.Status == OwnerStayStatus.Approved || (stay.Status == OwnerStayStatus.Cancelled && stay.CancelledAt > version.CutoffAt))
            select new { stay.StartDate, stay.EndDate, property.Name }).ToListAsync(ct);
        stayRows.AddRange(personalStays.Select(s => new StayRow(Text(language, "OwnerSlipOwnerStay"), s.StartDate.ToDateTime(TimeOnly.MinValue),
            s.EndDate.ToDateTime(TimeOnly.MinValue), s.Name, 0m, 0m)));
        stayRows = [.. stayRows.OrderBy(r => r.CheckIn).ThenBy(r => r.Guest, StringComparer.Ordinal)];

        var charges = entries.Where(e => !IsStayShare(e))
            .GroupBy(e => (e.EntryType, e.SourceType, e.SourceId, e.SourceReference))
            .Select(g => new ChargeRow(ChargeLabel(g.First(), language, portalVersion is null), -g.Sum(e => e.Amount)))
            .Where(r => r.Amount != 0m)
            .OrderBy(r => r.Label, StringComparer.Ordinal)
            .ToList();

        var title = Text(language, "OwnerSlipTitle", payout.SlipNumber?.ToString(CultureInfo.InvariantCulture) ?? "—", payout.PaidOn.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
        var blocks = new List<PdfBlock>
        {
            new PdfLetterhead(await logos.ReadAsync(issuer.LogoUrl, ct), IssuerLines(issuer), title, RecipientLines(owner)),
            StaysTable(stayRows, withholding, currency, language),
        };
        if (charges.Count > 0)
            blocks.Add(ChargesTable(charges, currency, language));

        var shares = stayRows.Sum(r => r.Share);
        var charged = charges.Sum(r => r.Amount);
        var totals = new List<PdfTotalLine> { new(Text(language, "OwnerSlipTotalShare"), Money(shares, currency, language)) };
        if (charged != 0m)
            totals.Add(new PdfTotalLine(Text(language, "OwnerSlipTotalCharges"), Money(charged, currency, language)));
        var earlier = payout.GrossAmount - (shares - charged);
        if (earlier != 0m)
            totals.Add(new PdfTotalLine(Text(language, "OwnerSlipOtherAmounts"), Money(earlier, currency, language)));
        if (payout.WithholdingAmount > 0m)
            totals.Add(new PdfTotalLine(Text(language, "OwnerSlipTotalWithheld"), Money(payout.WithholdingAmount, currency, language)));
        totals.Add(new PdfTotalLine(Text(language, "OwnerSlipNetToPay"), Money(payout.NetAmount, currency, language), Emphasis: true));
        blocks.Add(new PdfTotals(totals));

        var content = new PdfDocumentContent(title, blocks) { ShowTitle = false, Language = DocumentLanguages.CultureOf(language).Name };
        var number = payout.SlipNumber?.ToString(CultureInfo.InvariantCulture) ?? payout.Id.ToString("N")[..8];
        return new OwnerPayoutSlipFile($"distinta-{number}-{payout.PaidOn:yyyy-MM-dd}.pdf", renderer.Render(content));
    }

    public static string Money(decimal amount, string currency, string language)
    {
        var symbol = currency switch
        {
            StayCurrency.Euro => "€",
            _ => currency,
        };
        var sign = amount < 0m ? "-" : string.Empty;
        return sign + symbol + Math.Abs(amount).ToString("N2", DocumentLanguages.CultureOf(language));
    }

    public static IReadOnlyList<string> IssuerLines(FiscalIssuerSnapshot issuer)
    {
        var lines = new List<string> { issuer.DisplayName };
        var street = string.Join(' ', new[] { issuer.AddressStreet, issuer.AddressCivic }.Where(t => !string.IsNullOrWhiteSpace(t)));
        if (street.Length > 0)
            lines.Add(street);
        var city = string.Join(' ', new[] { issuer.PostalCode, issuer.City, issuer.Province is { Length: > 0 } p ? $"({p})" : null }.Where(t => !string.IsNullOrWhiteSpace(t)));
        if (city.Length > 0)
            lines.Add(city);
        if (issuer.IsSwiss && !string.IsNullOrWhiteSpace(issuer.SwissVatNumber))
            lines.Add(issuer.SwissVatNumber);
        else if (!string.IsNullOrWhiteSpace(issuer.VatNumber))
            lines.Add("P.IVA " + issuer.VatNumber);
        return lines;
    }

    private static List<string> RecipientLines(PropertyOwner owner)
    {
        var name = !string.IsNullOrWhiteSpace(owner.LegalName) ? owner.LegalName.Trim() : $"{owner.FirstName} {owner.LastName}".Trim();
        var lines = new List<string> { name };
        if (!string.IsNullOrWhiteSpace(owner.BillingStreet))
            lines.Add(string.Join(' ', new[] { owner.BillingStreet.Trim(), owner.BillingCivic }.Where(t => !string.IsNullOrWhiteSpace(t))));
        var city = string.Join(' ', new[] { owner.BillingPostalCode, owner.BillingCity, owner.BillingProvince is { Length: > 0 } province ? $"({province})" : null }.Where(t => !string.IsNullOrWhiteSpace(t)));
        if (city.Length > 0)
            lines.Add(city);
        if (!string.IsNullOrWhiteSpace(owner.FiscalCode))
            lines.Add("C.F. " + owner.FiscalCode.Trim());
        return lines;
    }

    private PdfTable StaysTable(IReadOnlyList<StayRow> rows, bool withholding, string currency, string language)
    {
        var columns = new List<PdfTableColumn>
        {
            new(Text(language, "OwnerSlipColumnBooking"), 2.4),
            new(Text(language, "OwnerSlipColumnCheckIn"), 1.7),
            new(Text(language, "OwnerSlipColumnCheckOut"), 1.7),
            new(Text(language, "OwnerSlipColumnProperty"), 2.1),
            new(Text(language, "OwnerSlipColumnOwnerTotal"), 2.1, PdfCellAlignment.Right),
        };
        if (withholding)
        {
            columns.Add(new PdfTableColumn(Text(language, "OwnerSlipColumnTax"), 1.25, PdfCellAlignment.Right));
            columns.Add(new PdfTableColumn(Text(language, "OwnerSlipColumnNet"), 1.55, PdfCellAlignment.Right));
        }

        var cells = rows.Select(r =>
        {
            var row = new List<string> { r.Guest, Day(r.CheckIn), Day(r.CheckOut), r.Property, Money(r.Share, currency, language) };
            if (withholding)
            {
                row.Add(Money(r.Tax, currency, language));
                row.Add(Money(r.Share - r.Tax, currency, language));
            }

            return (IReadOnlyList<string>)row;
        }).ToList();
        return new PdfTable(columns, cells) { Style = PdfTableStyle.Lines };
    }

    private PdfTable ChargesTable(IReadOnlyList<ChargeRow> rows, string currency, string language)
    {
        var columns = new List<PdfTableColumn>
        {
            new(Text(language, "OwnerSlipColumnCharges"), 6),
            new(Text(language, "OwnerSlipColumnAmount"), 1.6, PdfCellAlignment.Right),
        };
        return new PdfTable(columns, rows.Select(r => (IReadOnlyList<string>)[r.Label, Money(r.Amount, currency, language)]).ToList())
        {
            Style = PdfTableStyle.Lines,
        };
    }

    private string ChargeLabel(OwnerLedgerEntry entry, string language, bool agencyCopy) => entry switch
    {
        { SourceType: OwnerLedgerSourceType.CleaningRequest } => Text(language, "OwnerSlipCleaning", entry.ServiceDate.ToString("dd.MM.yy", CultureInfo.InvariantCulture)),
        { EntryType: OwnerLedgerEntryType.AgencyVat } => Text(language, "OwnerSlipVat"),
        _ when agencyCopy && !string.IsNullOrWhiteSpace(entry.Description) => entry.Description.Trim(),
        { EntryType: OwnerLedgerEntryType.AgencyCommission } => Text(language, "StatementFileCommissionHeading"),
        { EntryType: OwnerLedgerEntryType.ChannelFee } => Text(language, "StatementFileChannelFeesHeading"),
        _ => Text(language, "OwnerSlipOtherCharge"),
    };

    private static bool IsStayShare(OwnerLedgerEntry entry)
    {
        if (entry.SourceType is not (OwnerLedgerSourceType.Booking or OwnerLedgerSourceType.Payment) || StayOf(entry) is null)
            return false;

        // A contractual split defines the owner's share of the stay. Independently billed fees belong among the deductions.
        return entry.EntryType == OwnerLedgerEntryType.BookingRevenue
            || (entry.EntryType is OwnerLedgerEntryType.ChannelFee or OwnerLedgerEntryType.AgencyCommission
                && entry.RuleVersion?.StartsWith(OwnerAccountingService.SettlementRuleVersionPrefix, StringComparison.Ordinal) == true);
    }

    private static Guid? StayOf(OwnerLedgerEntry entry) =>
        entry.SourceType == OwnerLedgerSourceType.Booking ? entry.SourceId
        : Guid.TryParseExact(entry.SourceReference, "N", out var booking) ? booking : null;

    private static string Day(DateTime? day) => day?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty;

    private string Text(string language, string key, params object[] args) => texts.Get(key, language, args);

    private sealed record StayRow(string Guest, DateTime? CheckIn, DateTime? CheckOut, string Property, decimal Share, decimal Tax);

    private sealed record ChargeRow(string Label, decimal Amount);
}
