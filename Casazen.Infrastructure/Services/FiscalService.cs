using System.Security.Claims;
using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// STR fiscal area (issue #3, CO-18). Rules and sources: <c>.claude/context/regulations/fiscale.md</c> § CO-18, values in
/// <see cref="ShortStayFiscalOptions"/>. The short-rental threshold and the one 21% cedolare unit are per taxpayer (titolare
/// fiscale: <see cref="Property.TaxpayerFiscalCode"/>, else the org tax profile) and per tax year, counting only the
/// apartments with short-term stays in that year. Over the threshold the activity is presumed a business: cedolare and
/// IRPEF-ordinaria are refused, the host is warned, and no OTA withholding is computed by default. The reports for the
/// accountant (CO-19) are in <c>FiscalService.Reports.cs</c>.
/// </summary>
public partial class FiscalService(
    AppDbContext db,
    IPdfDocumentRenderer pdfRenderer,
    IOptions<ShortStayFiscalOptions> fiscalOptions,
    TimeProvider? timeProvider = null,
    IHttpContextAccessor? httpContext = null)
    : IFiscalRegimeService, IFiscalReportingService
{
    /// <summary>Taxpayer key of the org tax profile when it has no codice fiscale.</summary>
    private const string OrgProfileKey = "";

    private static readonly Regex PartitaIvaPattern = new("^[0-9]{11}$", RegexOptions.Compiled);

    private readonly ShortStayFiscalOptions _rules = fiscalOptions.Value;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<FiscalRegimeSnapshot> GetRegimeAsync(Guid orgId, int taxYear, CancellationToken cancellationToken = default)
    {
        ValidateTaxYear(taxYear);
        var org = await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, cancellationToken)
            ?? throw new KeyNotFoundException("Org not found");

        var view = await LoadYearAsync(orgId, org.FiscalCode, taxYear, trackAssignments: false, cancellationToken);
        var rows = view.Candidates.Select(p => view.BuildRow(p, org.HasPartitaIva)).ToList();

        return new FiscalRegimeSnapshot(
            taxYear,
            view.Candidates.Count(p => p.ShortStay),
            view.Taxpayers.Any(t => t.ThresholdExceeded),
            org.HasPartitaIva,
            FiscalCopy.Disclaimer,
            rows,
            _rules.MaxApartmentsPerTaxpayer,
            _rules.ThresholdSource,
            view.Taxpayers.Select(t => t.ToSummary()).ToList());
    }

    public async Task<FiscalPropertyRow> AssignRegimeAsync(
        Guid orgId,
        Guid propertyId,
        int taxYear,
        StrFiscalRegime regime,
        bool? isPrimaryForCedolare,
        CancellationToken cancellationToken = default)
    {
        ValidateTaxYear(taxYear);
        if (!Enum.IsDefined(regime))
            throw new FiscalValidationException("fiscal_regime_unknown", "FiscalRegimeUnknown");

        var org = await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, cancellationToken)
            ?? throw new KeyNotFoundException("Org not found");
        if (!await db.Properties.AnyAsync(p => p.Id == propertyId && p.OrgId == orgId, cancellationToken))
            throw new KeyNotFoundException("Property not found");

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));

        var view = await LoadYearAsync(orgId, org.FiscalCode, taxYear, trackAssignments: true, cancellationToken);
        var property = view.Candidates.FirstOrDefault(p => p.Id == propertyId)
            ?? throw new DomainRuleException("fiscal_property_not_eligible", "FiscalPropertyNotEligible", taxYear);
        var taxpayer = view.TaxpayerOf(property);

        if (FiscalCopy.IsShortRentalRegime(regime) && view.WouldExceedThreshold(property))
        {
            // fiscale.md C3: beyond the threshold the short-rental regime (and IRPEF without partita IVA) is not available.
            throw new DomainConflictException(
                "fiscal_short_stay_threshold_exceeded",
                "FiscalShortStayThresholdExceeded",
                _rules.MaxApartmentsPerTaxpayer,
                taxYear);
        }

        // The org tax profile says whether it has a partita IVA; for another taxpayer CasaZen has no such data.
        if (FiscalCopy.IsImpresaRegime(regime) && !FiscalYearView.ImpresaAvailable(taxpayer, org.HasPartitaIva))
            throw new DomainRuleException("fiscal_partita_iva_required", "FiscalPartitaIvaRequired");

        if (regime == StrFiscalRegime.CedolareSecca21)
        {
            foreach (var other in view.ReducedRateAssignmentsOf(taxpayer).Where(y => y.PropertyId != propertyId))
            {
                other.IsPrimaryForCedolare = false;
                if (other.Regime == StrFiscalRegime.CedolareSecca21)
                    other.Regime = StrFiscalRegime.CedolareSecca26;
                other.UpdatedAt = DateTime.UtcNow;
            }
        }

        if (!view.Assignments.TryGetValue(propertyId, out var existing))
        {
            existing = new PropertyFiscalYear
            {
                OrgId = orgId,
                PropertyId = propertyId,
                TaxYear = taxYear,
            };
            db.PropertyFiscalYears.Add(existing);
        }

        existing.Regime = regime;
        existing.IsPrimaryForCedolare = regime == StrFiscalRegime.CedolareSecca21;
        existing.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        var updated = await LoadYearAsync(orgId, org.FiscalCode, taxYear, trackAssignments: false, cancellationToken);
        return updated.BuildRow(updated.Candidates.Single(p => p.Id == propertyId), org.HasPartitaIva);
    }

    public async Task<FiscalPropertyTaxpayer> SetPropertyTaxpayerAsync(
        Guid orgId,
        Guid propertyId,
        string? fiscalCode,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeFiscalCode(fiscalCode);
        if (normalized is not null && !ItalianFiscalCode.IsValidPersonCode(normalized))
            throw new DomainRuleException("invalid_taxpayer_fiscal_code", "FiscalTaxpayerCodeInvalid");

        var org = await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, cancellationToken)
            ?? throw new KeyNotFoundException("Org not found");

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));

        var property = await db.Properties.FirstOrDefaultAsync(p => p.Id == propertyId && p.OrgId == orgId, cancellationToken)
            ?? throw new KeyNotFoundException("Property not found");

        if (property.TaxpayerFiscalCode != normalized)
        {
            await EnsureReducedRateUnitFreeAsync(orgId, org.FiscalCode, propertyId, normalized, cancellationToken);
            property.TaxpayerFiscalCode = normalized;
            property.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return new FiscalPropertyTaxpayer(propertyId, normalized is null ? null : PersonalDataMasking.MaskFiscalCode(normalized));
    }

    public async Task<FiscalTaxProfile> GetTaxProfileAsync(Guid orgId, CancellationToken cancellationToken = default)
    {
        var org = await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, cancellationToken)
            ?? throw new KeyNotFoundException("Org not found");
        return MapProfile(org);
    }

    public async Task<FiscalTaxProfile> UpdateTaxProfileAsync(
        Guid orgId,
        FiscalTaxProfileUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var org = await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, cancellationToken)
            ?? throw new KeyNotFoundException("Org not found");

        var previousVat = org.PartitaIvaNumber;
        var hasPartitaIva = update.HasPartitaIva ?? org.HasPartitaIva;
        if (hasPartitaIva)
        {
            var number = update.PartitaIvaNumber ?? org.PartitaIvaNumber;
            var digits = new string((number ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
            if (digits.StartsWith("IT", StringComparison.Ordinal))
                digits = digits[2..];
            if (!PartitaIvaPattern.IsMatch(digits))
                throw new FiscalValidationException("fiscal_tax_identifier_invalid", "FiscalTaxIdentifierInvalid");
            org.PartitaIvaNumber = digits;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(update.PartitaIvaNumber))
                throw new FiscalValidationException("fiscal_tax_identifier_invalid", "FiscalTaxIdentifierInvalid");
            org.PartitaIvaNumber = null;
        }

        if (update.FiscalCode is not null)
        {
            var cf = NormalizeFiscalCode(update.FiscalCode);
            if (cf is not null && !ItalianFiscalCode.IsValid(cf))
                throw new FiscalValidationException("fiscal_tax_identifier_invalid", "FiscalTaxIdentifierInvalid");
            org.FiscalCode = cf;
        }

        if (previousVat != org.PartitaIvaNumber &&
            await db.OrgFiscalIssuerProfiles.OfOrganization(orgId).SingleOrDefaultAsync(cancellationToken) is { } profile)
        {
            var principal = httpContext?.HttpContext?.User;
            var actor = principal?.FindFirst("sub")?.Value ?? principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "system";
            await FiscalDelegationService.RevokeAsync(db, profile, actor, _clock.GetUtcNow().UtcDateTime, vatChanged: true, cancellationToken);
        }
        org.HasPartitaIva = hasPartitaIva;
        org.FiscalDataRetentionUntil ??= new DateTime(_clock.TodayInRome().Year + 10, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        org.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return MapProfile(org);
    }

    public async Task<FiscalSimulateResult> SimulateAsync(
        Guid orgId,
        int taxYear,
        int? hypotheticalStrCount,
        CancellationToken cancellationToken = default)
    {
        ValidateTaxYear(taxYear);
        int count;
        if (hypotheticalStrCount is int hypothetical)
        {
            count = hypothetical;
        }
        else
        {
            var orgFiscalCode = await db.Orgs.AsNoTracking()
                .Where(o => o.Id == orgId)
                .Select(o => o.FiscalCode)
                .FirstOrDefaultAsync(cancellationToken);
            var view = await LoadYearAsync(orgId, orgFiscalCode, taxYear, trackAssignments: false, cancellationToken);
            count = view.Taxpayers.Select(t => t.ShortStayApartmentCount).DefaultIfEmpty(0).Max();
        }

        if (count < 0)
            throw new FiscalValidationException("fiscal_simulation_count_invalid", "FiscalSimulationCountInvalid");

        var exceeded = ThresholdApplies(taxYear) && count > _rules.MaxApartmentsPerTaxpayer;
        var label = count switch
        {
            0 => "None",
            _ when exceeded => "RequiresPartitaIva",
            1 => nameof(StrFiscalRegime.CedolareSecca21),
            _ => nameof(StrFiscalRegime.CedolareSecca26),
        };
        return new FiscalSimulateResult(label, exceeded, FiscalCopy.Disclaimer);
    }

    public async Task EnsureWithholdingAllowedAsync(
        Booking booking, bool? applyOtaWithholding, decimal? manualWithholdingTax, CancellationToken cancellationToken = default)
    {
        if (applyOtaWithholding != true && manualWithholdingTax is not > 0m)
            return;

        var country = await db.Properties.IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(p => p.Id == booking.PropertyId && p.OrgId == booking.OrgId)
            .Select(p => p.Country)
            .FirstOrDefaultAsync(cancellationToken);
        if (!TouristTaxComune.IsItalianCountry(country))
            throw new DomainRuleException(WithholdingErrors.PropertyNotInItaly, WithholdingErrors.PropertyNotInItalyMessageKey);
    }

    public async Task ApplyWithholdingOnCreateAsync(Payment payment, Booking booking, bool? applyOtaWithholding, decimal? manualWithholdingTax)
    {
        await EnsureWithholdingAllowedAsync(booking, applyOtaWithholding, manualWithholdingTax);
        var isOta = FiscalCopy.IsOtaBookingSource(booking.Source);
        var auto = isOta && applyOtaWithholding switch
        {
            true => true,
            false => false,
            null => await IsShortRentalContractAsync(booking),
        };
        if (auto)
        {
            payment.OtaWithholdingTax = FiscalCopy.CalculateOtaWithholding(payment.Amount, _rules.OtaWithholdingRate);
            payment.WithholdingTaxApplied = payment.OtaWithholdingTax > 0;
            payment.NetAmountAfterWithholding = payment.Amount - payment.OtaWithholdingTax;
            payment.WithholdingSource = WithholdingSource.AutoOta;
        }
        else if (manualWithholdingTax is decimal manual && manual >= 0)
        {
            payment.OtaWithholdingTax = decimal.Round(manual, 2, MidpointRounding.AwayFromZero);
            payment.WithholdingTaxApplied = payment.OtaWithholdingTax > 0;
            payment.NetAmountAfterWithholding = payment.Amount - payment.OtaWithholdingTax;
            payment.WithholdingSource = WithholdingSource.Manual;
        }
        else
        {
            payment.OtaWithholdingTax = 0;
            payment.WithholdingTaxApplied = false;
            payment.NetAmountAfterWithholding = payment.Amount;
            payment.WithholdingSource = WithholdingSource.None;
        }
    }

    private async Task<bool> IsShortRentalContractAsync(Booking booking, CancellationToken cancellationToken = default)
    {
        if (!IsShortStay(booking.CheckInDate, booking.CheckOutDate)
            || !await db.Properties.IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
                .AnyAsync(p => p.Id == booking.PropertyId && p.OrgId == booking.OrgId
                    && p.Country == "IT", cancellationToken))
            return false;

        var taxYear = booking.CheckInDate.Year;
        var assignment = await db.PropertyFiscalYears.AsNoTracking()
            .FirstOrDefaultAsync(y => y.PropertyId == booking.PropertyId && y.TaxYear == taxYear, cancellationToken);
        if (assignment is not null && FiscalCopy.IsImpresaRegime(assignment.Regime))
            return false;

        if (!ThresholdApplies(taxYear))
            return true;

        var orgFiscalCode = await db.Orgs.AsNoTracking()
            .Where(o => o.Id == booking.OrgId)
            .Select(o => o.FiscalCode)
            .FirstOrDefaultAsync(cancellationToken);
        var view = await LoadYearAsync(booking.OrgId, orgFiscalCode, taxYear, trackAssignments: false, cancellationToken);
        return !view.TryGetProperty(booking.PropertyId, out var property) || !view.TaxpayerOf(property).ThresholdExceeded;
    }

    private async Task EnsureReducedRateUnitFreeAsync(
        Guid orgId,
        string? orgFiscalCode,
        Guid propertyId,
        string? newTaxpayerFiscalCode,
        CancellationToken cancellationToken)
    {
        var reducedYears = await db.PropertyFiscalYears.AsNoTracking()
            .Where(y => y.PropertyId == propertyId
                && (y.IsPrimaryForCedolare || y.Regime == StrFiscalRegime.CedolareSecca21))
            .Select(y => y.TaxYear)
            .ToListAsync(cancellationToken);
        if (reducedYears.Count == 0)
            return;

        var orgKey = NormalizeFiscalCode(orgFiscalCode) ?? OrgProfileKey;
        var newKey = newTaxpayerFiscalCode ?? orgKey;
        var siblings = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.Id != propertyId)
            .Select(p => new { p.Id, p.TaxpayerFiscalCode })
            .ToListAsync(cancellationToken);
        var sameTaxpayer = siblings
            .Where(p => (NormalizeFiscalCode(p.TaxpayerFiscalCode) ?? orgKey) == newKey)
            .Select(p => p.Id)
            .ToList();
        var takenYear = await db.PropertyFiscalYears.AsNoTracking()
            .Where(y => y.OrgId == orgId
                && sameTaxpayer.Contains(y.PropertyId)
                && reducedYears.Contains(y.TaxYear)
                && (y.IsPrimaryForCedolare || y.Regime == StrFiscalRegime.CedolareSecca21))
            .OrderBy(y => y.TaxYear)
            .Select(y => (int?)y.TaxYear)
            .FirstOrDefaultAsync(cancellationToken);
        if (takenYear is int year)
            throw new DomainConflictException("fiscal_reduced_rate_unit_taken", "FiscalReducedRateUnitTaken", year);
    }

    /// <summary>
    /// The org's properties for <paramref name="taxYear"/>, grouped by taxpayer. Candidates are the properties shown in the
    /// fiscal area: active ones not only let long-term in the year, plus any property with short-term stays in the year.
    /// Only the latter count toward the threshold (fiscale.md C4: apartments let short-term in the tax year).
    /// </summary>
    /// <param name="scope">
    /// The caller's reach (AM-03): it only marks which properties the caller may see (<c>YearProperty.InScope</c>), the
    /// threshold of a taxpayer is always computed on all the org's apartments. <c>null</c> = every property.
    /// </param>
    private async Task<FiscalYearView> LoadYearAsync(
        Guid orgId,
        string? orgFiscalCode,
        int taxYear,
        bool trackAssignments,
        CancellationToken cancellationToken,
        HostScope? scope = null)
    {
        var (yearStart, yearEnd) = YearBounds(taxYear);
        var stays = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId
                && b.CheckInDate >= yearStart
                && b.CheckInDate < yearEnd
                && (b.Status == BookingStatus.Confirmed
                    || b.Status == BookingStatus.CheckedIn
                    || b.Status == BookingStatus.CheckedOut))
            .Select(b => new { b.PropertyId, b.CheckInDate, b.CheckOutDate })
            .ToListAsync(cancellationToken);
        var shortStayPropertyIds = stays
            .Where(b => IsShortStay(b.CheckInDate, b.CheckOutDate))
            .Select(b => b.PropertyId)
            .ToHashSet();

        var leasedPropertyIds = (await db.LeaseContracts.AsNoTracking()
                .Where(l => l.OrgId == orgId && l.StartDate < yearEnd && l.CurrentTermEndDate >= yearStart)
                .Select(l => l.PropertyId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        // IgnoreQueryFilters([SoftDeleteQueryFilter]) (PC-05, A2-18), tenant filter kept: a property soft-deleted during
        // or after the tax year was still the org's that year, so its stays keep counting toward the threshold and it
        // keeps its line in the year's reports. One deleted before the year started is left out.
        var properties = await db.Properties.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(p => p.OrgId == orgId && p.Country == "IT"
                && (!p.IsDeleted || p.DeletedAt == null || p.DeletedAt >= yearStart))
            .Select(p => new { p.Id, p.Name, p.IsActive, p.IsDeleted, p.TaxpayerFiscalCode })
            .ToListAsync(cancellationToken);

        // The properties the caller reaches, only when it does not reach them all: one query in SQL (InScope), because the
        // list above is the whole org's (the threshold needs it) and the report must show the caller's own lines.
        HashSet<Guid>? inScope = null;
        if (scope is { IsOrgWide: false })
        {
            inScope = (await db.Properties.AsNoTracking()
                    .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
                    .Where(p => p.OrgId == orgId)
                    .InScope(scope)
                    .Select(p => p.Id)
                    .ToListAsync(cancellationToken))
                .ToHashSet();
        }

        var assignmentsQuery = db.PropertyFiscalYears.Where(y => y.OrgId == orgId && y.TaxYear == taxYear);
        if (!trackAssignments)
            assignmentsQuery = assignmentsQuery.AsNoTracking();
        var assignments = await assignmentsQuery.ToDictionaryAsync(y => y.PropertyId, cancellationToken);

        var orgKey = NormalizeFiscalCode(orgFiscalCode) ?? OrgProfileKey;
        var all = properties
            .Select(p =>
            {
                var shortStay = shortStayPropertyIds.Contains(p.Id);
                var candidate = shortStay || (!p.IsDeleted && p.IsActive && !leasedPropertyIds.Contains(p.Id));
                var taxpayerCode = NormalizeFiscalCode(p.TaxpayerFiscalCode);
                return new YearProperty(
                    p.Id, p.Name, taxpayerCode ?? orgKey, taxpayerCode, candidate, shortStay, inScope is null || inScope.Contains(p.Id));
            })
            .ToDictionary(p => p.Id);

        return new FiscalYearView(orgKey, all, assignments, _rules, ThresholdApplies(taxYear));
    }

    private bool IsShortStay(DateTime checkIn, DateTime checkOut) =>
        (checkOut.Date - checkIn.Date).TotalDays <= _rules.MaxStayNights;

    private bool ThresholdApplies(int taxYear) => taxYear >= _rules.ThresholdFromTaxYear;

    private static string? NormalizeFiscalCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
    }

    private static FiscalTaxProfile MapProfile(Org org) =>
        new(org.HasPartitaIva, org.PartitaIvaNumber, org.FiscalCode, org.FiscalDataRetentionUntil);

    private static void ValidateTaxYear(int taxYear)
    {
        if (taxYear is < 2026 or > 2100)
            throw new FiscalValidationException("fiscal_tax_year_invalid", "FiscalTaxYearInvalid");
    }

    private static (DateTime Start, DateTime End) YearBounds(int taxYear) =>
        (new DateTime(taxYear, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(taxYear + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    private sealed record YearProperty(
        Guid Id,
        string Name,
        string TaxpayerKey,
        string? TaxpayerFiscalCode,
        bool IsCandidate,
        bool ShortStay,
        bool InScope);

    private sealed record TaxpayerYear(
        int Index,
        string Key,
        string? FiscalCode,
        bool IsOrgTaxProfile,
        int ShortStayApartmentCount,
        bool ThresholdExceeded,
        Guid? ReducedRatePropertyId)
    {
        public FiscalTaxpayerSummary ToSummary() => new(
            Index,
            FiscalCode is null ? null : PersonalDataMasking.MaskFiscalCode(FiscalCode),
            IsOrgTaxProfile,
            ShortStayApartmentCount,
            ThresholdExceeded,
            ReducedRatePropertyId);
    }

    private sealed class FiscalYearView
    {
        private readonly IReadOnlyDictionary<Guid, YearProperty> _properties;
        private readonly Dictionary<string, TaxpayerYear> _taxpayers;
        private readonly ShortStayFiscalOptions _rules;
        private readonly bool _thresholdApplies;

        public FiscalYearView(
            string orgKey,
            IReadOnlyDictionary<Guid, YearProperty> properties,
            Dictionary<Guid, PropertyFiscalYear> assignments,
            ShortStayFiscalOptions rules,
            bool thresholdApplies)
        {
            _properties = properties;
            Assignments = assignments;
            _rules = rules;
            _thresholdApplies = thresholdApplies;
            Candidates = properties.Values.Where(p => p.IsCandidate).OrderBy(p => p.Name).ThenBy(p => p.Id).ToList();

            _taxpayers = Candidates
                .GroupBy(p => p.TaxpayerKey)
                .OrderBy(g => g.Key == orgKey ? 0 : 1)
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select((g, index) =>
                {
                    var count = g.Count(p => p.ShortStay);
                    var reduced = assignments.Values
                        .Where(y => IsReducedRate(y) && properties.TryGetValue(y.PropertyId, out var p) && p.TaxpayerKey == g.Key)
                        .Select(y => (Guid?)y.PropertyId)
                        .FirstOrDefault();
                    var fiscalCode = g.Key == OrgProfileKey ? null : g.Key;
                    return new TaxpayerYear(
                        index,
                        g.Key,
                        fiscalCode,
                        g.Key == orgKey,
                        count,
                        thresholdApplies && count > rules.MaxApartmentsPerTaxpayer,
                        reduced);
                })
                .ToDictionary(t => t.Key, StringComparer.Ordinal);
        }

        public IReadOnlyList<YearProperty> Candidates { get; }

        public Dictionary<Guid, PropertyFiscalYear> Assignments { get; }

        public IEnumerable<TaxpayerYear> Taxpayers => _taxpayers.Values.OrderBy(t => t.Index);

        public bool TryGetProperty(Guid propertyId, out YearProperty property)
        {
            if (_properties.TryGetValue(propertyId, out var found) && found.IsCandidate)
            {
                property = found;
                return true;
            }

            property = null!;
            return false;
        }

        public TaxpayerYear TaxpayerOf(YearProperty property) => _taxpayers[property.TaxpayerKey];

        /// <summary>
        /// The taxpayer of any property of the org, candidate or not (e.g. deactivated with payments this year), when that
        /// taxpayer has candidates in the year; null otherwise.
        /// </summary>
        public TaxpayerYear? TaxpayerOfAny(Guid propertyId) =>
            _properties.TryGetValue(propertyId, out var property) && _taxpayers.TryGetValue(property.TaxpayerKey, out var taxpayer)
                ? taxpayer
                : null;

        /// <summary>
        /// Whether the taxpayer would be over the threshold with this apartment let short-term too. Besides the apartments
        /// with short-term stays, it counts those the host already declared short-term for the year (a cedolare or
        /// IRPEF-ordinaria regime assigned): otherwise a third apartment could get cedolare before its first booking.
        /// </summary>
        public bool WouldExceedThreshold(YearProperty property)
        {
            if (!_thresholdApplies)
                return false;

            var taxpayerKey = property.TaxpayerKey;
            var declared = Candidates.Count(p =>
                p.TaxpayerKey == taxpayerKey
                && (p.Id == property.Id
                    || p.ShortStay
                    || (Assignments.TryGetValue(p.Id, out var assignment) && FiscalCopy.IsShortRentalRegime(assignment.Regime))));
            return declared > _rules.MaxApartmentsPerTaxpayer;
        }

        public IEnumerable<PropertyFiscalYear> ReducedRateAssignmentsOf(TaxpayerYear taxpayer) =>
            Assignments.Values.Where(y =>
                IsReducedRate(y)
                && _properties.TryGetValue(y.PropertyId, out var p)
                && p.TaxpayerKey == taxpayer.Key);

        /// <summary>
        /// Impresa regimes need the partita IVA of the org tax profile; for another taxpayer CasaZen has no such data and
        /// does not block them.
        /// </summary>
        public static bool ImpresaAvailable(TaxpayerYear taxpayer, bool orgHasPartitaIva) =>
            !taxpayer.IsOrgTaxProfile || orgHasPartitaIva;

        /// <summary>
        /// Builds the row for the property. The regime is never applied automatically; the user must confirm it by calling
        /// AssignRegimeAsync. <c>RegimeConfirmed</c> is set only when an explicit assignment exists in the database.
        /// CO-18: CasaZen considers a single owner; co-ownership quota is not calculated (PO 2026-10-08).
        /// </summary>
        public FiscalPropertyRow BuildRow(YearProperty property, bool orgHasPartitaIva)
        {
            var taxpayer = TaxpayerOf(property);
            Assignments.TryGetValue(property.Id, out var assignment);
            var assigned = assignment?.Regime;
            var cedolareRate = assigned switch
            {
                StrFiscalRegime.CedolareSecca21 => _rules.CedolareReducedRate,
                StrFiscalRegime.CedolareSecca26 => _rules.CedolareRate,
                _ => (decimal?)null,
            };
            var taxNote = taxpayer.ThresholdExceeded
                ? FiscalTaxNotes.ThresholdExceeded
                : assigned == StrFiscalRegime.IrpefOrdinaria ? FiscalTaxNotes.IrpefOrdinariaNotComputed : null;

            var available = new List<StrFiscalRegime>();
            if (!WouldExceedThreshold(property))
            {
                available.AddRange(
                    [StrFiscalRegime.CedolareSecca21, StrFiscalRegime.CedolareSecca26, StrFiscalRegime.IrpefOrdinaria]);
            }

            if (ImpresaAvailable(taxpayer, orgHasPartitaIva))
                available.AddRange([StrFiscalRegime.RegimeOrdinario, StrFiscalRegime.RegimeForfettario]);

            return new FiscalPropertyRow(
                property.Id,
                property.Name,
                Recommend(property, taxpayer, orgHasPartitaIva),
                assigned,
                assignment?.IsPrimaryForCedolare == true,
                property.ShortStay,
                taxpayer.Index,
                cedolareRate,
                taxNote,
                available,
                RegimeConfirmed: assignment is not null);
        }

        /// <summary>
        /// Informative only (the regime is the taxpayer's choice and is never applied until AssignRegimeAsync): within
        /// the threshold, 21% for the designated unit (or the only apartment), 26% for the others; past it, impresa
        /// (regime ordinario) when a partita IVA is available (PO 2026-10-08).
        /// </summary>
        private StrFiscalRegime? Recommend(YearProperty property, TaxpayerYear taxpayer, bool orgHasPartitaIva)
        {
            if (taxpayer.ThresholdExceeded)
                return ImpresaAvailable(taxpayer, orgHasPartitaIva) ? StrFiscalRegime.RegimeOrdinario : null;
            if (WouldExceedThreshold(property))
                return null;
            if (taxpayer.ReducedRatePropertyId is Guid reduced)
                return reduced == property.Id ? StrFiscalRegime.CedolareSecca21 : StrFiscalRegime.CedolareSecca26;

            var count = taxpayer.ShortStayApartmentCount + (property.ShortStay ? 0 : 1);
            return count == 1 ? StrFiscalRegime.CedolareSecca21 : StrFiscalRegime.CedolareSecca26;
        }

        private static bool IsReducedRate(PropertyFiscalYear row) =>
            row.IsPrimaryForCedolare || row.Regime == StrFiscalRegime.CedolareSecca21;
    }
}
