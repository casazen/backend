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

    public async Task<OwnerPayoutSlipFile> RenderAsync(Guid orgId, Guid payoutId, string language, CancellationToken ct = default)
    {
        language = DocumentLanguages.Normalize(language);
        var payout = await db.OwnerPayouts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == payoutId && p.OrgId == orgId, ct)
            ?? throw new NotFoundException($"Owner payout {payoutId} was not found") { Code = OwnerPayoutErrors.PayoutNotFound, MessageKey = "OwnerPayoutNotFound" };
        var version = await db.OwnerStatementVersions.AsNoTracking().FirstAsync(v => v.Id == payout.OwnerStatementVersionId && v.OrgId == orgId, ct);
        var owner = await db.PropertyOwners.AsNoTracking().FirstAsync(o => o.Id == payout.PropertyOwnerId && o.OrgId == orgId, ct);
        var org = await db.Orgs.AsNoTracking().FirstAsync(o => o.Id == orgId, ct);
        var profile = payout.SlipIssuerProfileId is { } issuerId
            ? await db.OrgFiscalIssuerProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == issuerId && p.OrgId == orgId, ct)
            : await db.OrgFiscalIssuerProfiles.AsNoTracking().OfOrganization(orgId).FirstOrDefaultAsync(ct);
        var issuer = FiscalIssuerSnapshot.From(profile, org);

        var entries = await db.OwnerLedgerEntries.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.PropertyOwnerId == payout.PropertyOwnerId && e.PeriodYear == version.PeriodYear
                && e.PeriodMonth == version.PeriodMonth && e.PostedAt <= version.CutoffAt && !NotOnTheSlip.Contains(e.EntryType))
            .ToListAsync(ct);
        var rate = await db.TaxObligationEvidence.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.OwnerPayoutId == payout.Id && e.ReversesEvidenceId == null)
            .Select(e => new { e.RatePercent, e.Rounding })
            .FirstOrDefaultAsync(ct);

        var stays = entries.Where(e => e.SourceType is OwnerLedgerSourceType.Booking or OwnerLedgerSourceType.Payment && StayOf(e) is not null)
            .GroupBy(e => StayOf(e)!.Value)
            .ToList();
        var stayIds = stays.Select(g => g.Key).ToList();
        var bookings = await db.Bookings.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(b => b.OrgId == orgId && stayIds.Contains(b.Id))
            .Select(b => new { b.Id, b.CheckInDate, b.CheckOutDate, Guest = b.Guest.FirstName + " " + b.Guest.LastName, Property = b.Property.Name })
            .ToDictionaryAsync(b => b.Id, ct);

        var currency = StayCurrency.Normalize(version.Currency);
        var withholding = payout.WithholdingAmount > 0m && rate?.RatePercent is > 0m;
        var stayRows = stays
            .Select(g =>
            {
                var booking = bookings.GetValueOrDefault(g.Key);
                var share = g.Sum(e => e.Amount);
                var tax = withholding
                    ? PayoutFactRules.StayWithholding(
                        g.Where(e => e.EntryType == OwnerLedgerEntryType.BookingRevenue).Sum(e => e.WithholdingBaseOriginalAmount ?? e.OriginalAmount), rate!.RatePercent!.Value, rate.Rounding)
                    : 0m;
                return new StayRow(booking?.Guest.Trim() ?? string.Empty, booking?.CheckInDate, booking?.CheckOutDate, booking?.Property ?? string.Empty, share, tax);
            })
            .OrderBy(r => r.CheckIn)
            .ThenBy(r => r.Guest, StringComparer.Ordinal)
            .ToList();

        var charges = entries.Where(e => !stays.Any(g => g.Contains(e)))
            .GroupBy(e => (e.EntryType, e.SourceType, e.SourceId, e.SourceReference))
            .Select(g => new ChargeRow(ChargeLabel(g.First(), language), -g.Sum(e => e.Amount)))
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
            totals.Add(new PdfTotalLine(Text(language, "OwnerSlipTotalCharges"), Money(-charged, currency, language)));
        var earlier = payout.GrossAmount - (shares - charged);
        if (earlier != 0m)
            totals.Add(new PdfTotalLine(Text(language, "OwnerSlipOtherAmounts"), Money(earlier, currency, language)));
        if (payout.WithholdingAmount > 0m)
            totals.Add(new PdfTotalLine(Text(language, "OwnerSlipTotalWithheld"), Money(-payout.WithholdingAmount, currency, language)));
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
            lines.Add(owner.BillingStreet.Trim());
        var city = string.Join(' ', new[] { owner.BillingPostalCode, owner.BillingCity }.Where(t => !string.IsNullOrWhiteSpace(t)));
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
            new(Text(language, "OwnerSlipColumnBooking"), 3),
            new(Text(language, "OwnerSlipColumnCheckIn"), 1.4),
            new(Text(language, "OwnerSlipColumnCheckOut"), 1.4),
            new(Text(language, "OwnerSlipColumnProperty"), 2.4),
            new(Text(language, "OwnerSlipColumnOwnerTotal"), 1.6, PdfCellAlignment.Right),
        };
        if (withholding)
        {
            columns.Add(new PdfTableColumn(Text(language, "OwnerSlipColumnTax"), 1.4, PdfCellAlignment.Right));
            columns.Add(new PdfTableColumn(Text(language, "OwnerSlipColumnNet"), 1.6, PdfCellAlignment.Right));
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

    private string ChargeLabel(OwnerLedgerEntry entry, string language) => entry switch
    {
        { SourceType: OwnerLedgerSourceType.CleaningRequest } => Text(language, "OwnerSlipCleaning", entry.ServiceDate.ToString("dd.MM.yy", CultureInfo.InvariantCulture)),
        { EntryType: OwnerLedgerEntryType.AgencyVat } => Text(language, "OwnerSlipVat"),
        _ when !string.IsNullOrWhiteSpace(entry.Description) => entry.Description.Trim(),
        _ => Text(language, "OwnerSlipOtherCharge"),
    };

    private static Guid? StayOf(OwnerLedgerEntry entry) =>
        entry.SourceType == OwnerLedgerSourceType.Booking ? entry.SourceId
        : Guid.TryParseExact(entry.SourceReference, "N", out var booking) ? booking : null;

    private static string Day(DateTime? day) => day?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty;

    private string Text(string language, string key, params object[] args) => texts.Get(key, language, args);

    private sealed record StayRow(string Guest, DateTime? CheckIn, DateTime? CheckOut, string Property, decimal Share, decimal Tax);

    private sealed record ChargeRow(string Label, decimal Amount);
}
