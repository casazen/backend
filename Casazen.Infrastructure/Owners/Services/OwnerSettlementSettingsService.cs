using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Settlement;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed class OwnerSettlementSettingsService(
    AppDbContext db,
    IFileStorage storage,
    IFiscalTaxRuleResolver taxRules,
    TimeProvider time,
    ILogger<OwnerSettlementSettingsService> logger) : IOwnerSettlementSettingsService
{
    private const int MaxRows = 100;

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public async Task<PropertySettlementSettings> GetAsync(Guid orgId, Guid propertyId, CancellationToken ct = default)
    {
        await RequirePropertyAsync(orgId, propertyId, ct);
        var rules = await db.PropertySettlementRules.AsNoTracking().Where(r => r.OrgId == orgId && r.PropertyId == propertyId).OrderBy(r => r.SortOrder).ThenByDescending(r => r.UpdatedAt).ThenBy(r => r.Id).ToListAsync(ct);
        var items = await db.PropertyBookingRevenueItems.AsNoTracking().Where(r => r.OrgId == orgId && r.PropertyId == propertyId).OrderBy(r => r.ValidFrom).ToListAsync(ct);
        var charges = await db.OwnerPercentCharges.AsNoTracking().Where(r => r.OrgId == orgId && r.PropertyId == propertyId).OrderBy(r => r.SortOrder).ToListAsync(ct);
        var commissions = await db.PropertyChannelCommissions.AsNoTracking().Where(r => r.OrgId == orgId && r.PropertyId == propertyId)
            .OrderBy(r => r.Channel).ThenBy(r => r.ValidFrom).ToListAsync(ct);

        return new PropertySettlementSettings(
            rules.Select(r => new SettlementRuleModel(
                r.Id, SettlementChannels.Parse(r.Channels), r.ValidFrom, r.ValidTo, r.DateReference, r.ManagerPercent, r.PercentBase, r.DeductChannelCommission, r.DeductVat,
                r.StayVatPercent, r.CommissionsBorneBy, r.WithholdingOnCommissions, r.CedolareSecca, r.SplitFeesInReceipt, r.CleaningIn, r.ExtrasIn, r.TouristTaxIn,
                r.CommissionsIn, r.ChannelCommissionVatPercent, r.Priority, r.MinNights, r.MaxNights, r.MinimumFee, r.MaximumFee, r.ApplyDocumentRouting)).ToList(),
            items.Select(i => new RevenueItemModel(
                i.Id, i.Name, i.Amount, i.VatPercent, i.Frequency, i.GuestBasis, i.IncludeIn, i.WithholdingTreatment, i.IncludeInManagerPercent,
                SettlementChannels.Parse(i.Channels), i.DateReference, i.ValidFrom, i.ValidTo)).ToList(),
            charges.Select(c => new PercentChargeModel(
                c.Id, c.Description, c.Percent, c.OnStay, c.OnCommissions, c.OnCleaning, c.VatPercent, c.PercentIncludesVat, c.AmountPerBooking, c.Account,
                SettlementChannels.Parse(c.Channels), c.DateReference, c.ValidFrom, c.ValidTo, c.Basis)).ToList(),
            commissions.Select(c => new ChannelCommissionModel(c.Id, c.Channel, c.Percent, c.ValidFrom, c.ValidTo)).ToList());
    }

    public async Task<PropertySettlementSettings> SaveAsync(Guid orgId, Guid propertyId, PropertySettlementSettings settings, string? userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await RequirePropertyAsync(orgId, propertyId, ct);
        Validate(settings);
        var now = UtcNow;

        var rules = await db.PropertySettlementRules.Where(r => r.OrgId == orgId && r.PropertyId == propertyId).ToListAsync(ct);
        var ruleOrder = 0;
        Sync(rules, r => r.Id, settings.Rules, m => m.Id, db.PropertySettlementRules, () => new PropertySettlementRule { OrgId = orgId, PropertyId = propertyId, CreatedAt = now }, (row, m) => ApplyRule(row, m, now, userId, ruleOrder++));

        var items = await db.PropertyBookingRevenueItems.Where(r => r.OrgId == orgId && r.PropertyId == propertyId).ToListAsync(ct);
        Sync(items, r => r.Id, settings.RevenueItems, m => m.Id, db.PropertyBookingRevenueItems, () => new PropertyBookingRevenueItem { OrgId = orgId, PropertyId = propertyId, CreatedAt = now }, (row, m) => ApplyItem(row, m, now));

        var charges = await db.OwnerPercentCharges.Where(r => r.OrgId == orgId && r.PropertyId == propertyId).ToListAsync(ct);
        var order = 0;
        Sync(charges, r => r.Id, settings.PercentCharges, m => m.Id, db.OwnerPercentCharges, () => new OwnerPercentCharge { OrgId = orgId, PropertyId = propertyId, CreatedAt = now }, (row, m) => ApplyCharge(row, m, now, order++));

        var commissions = await db.PropertyChannelCommissions.Where(r => r.OrgId == orgId && r.PropertyId == propertyId).ToListAsync(ct);
        Sync(commissions, r => r.Id, settings.ChannelCommissions, m => m.Id, db.PropertyChannelCommissions, () => new PropertyChannelCommission { OrgId = orgId, PropertyId = propertyId, CreatedAt = now }, (row, m) => ApplyCommission(row, m));

        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Settlement setup of property {PropertyId} (org {OrgId}) saved by {UserId}: {Rules} rules, {Items} revenue items, {Charges} percent charges, {Commissions} channel commissions",
            propertyId, orgId, userId, settings.Rules.Count, settings.RevenueItems.Count, settings.PercentCharges.Count, settings.ChannelCommissions.Count);
        return await GetAsync(orgId, propertyId, ct);
    }

    public async Task<IReadOnlyList<SettlementCompany>> ListCompaniesAsync(Guid orgId, CancellationToken ct = default)
    {
        var profiles = await db.OrgFiscalIssuerProfiles.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.PropertyOwnerId == null)
            .ToListAsync(ct);
        var org = await db.Orgs.AsNoTracking().FirstAsync(o => o.Id == orgId, ct);
        return profiles
            .OrderBy(p => p.IsAdditionalEntity)
            .ThenBy(p => p.LegalName, StringComparer.OrdinalIgnoreCase)
            .Select(p => CompanyOf(p, org))
            .ToList();
    }

    public async Task<SettlementCompany> SaveCompanyAsync(Guid orgId, Guid? companyId, SettlementCompanyCommand command, string? userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        Require(command.OwnerInvoiceNumberDigits is >= 0 and <= FiscalNumberFormat.MaxNumberDigits, "ownerInvoiceNumberDigits");
        Require(Enum.IsDefined(command.OwnerInvoiceSeriesPlacement), "ownerInvoiceSeriesPlacement");
        Require(command.Bic is null || command.Bic.Trim().Length is >= 8 and <= OrgFiscalIssuerProfile.BicMaxLength, "bic");

        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var profile = companyId is { } id
            ? await db.OrgFiscalIssuerProfiles.FirstOrDefaultAsync(p => p.Id == id && p.OrgId == orgId && p.PropertyOwnerId == null, ct) ?? throw CompanyNotFound()
            : null;
        if (profile is null)
        {
            profile = new OrgFiscalIssuerProfile { OrgId = orgId, IsAdditionalEntity = true };
            db.OrgFiscalIssuerProfiles.Add(profile);
        }

        if (profile.IsAdditionalEntity)
        {
            var previous = (profile.VatNumber, profile.CountryCode);
            ApplyIdentity(profile, command);
            if (previous != (profile.VatNumber, profile.CountryCode))
                await FiscalDelegationService.RevokeAsync(db, profile, userId ?? "system", UtcNow, vatChanged: true, ct);
        }

        profile.Bic = Clean(command.Bic)?.ToUpperInvariant();
        profile.OwnerInvoiceNumberDigits = command.OwnerInvoiceNumberDigits;
        profile.OwnerInvoiceSeriesPlacement = command.OwnerInvoiceSeriesPlacement;
        profile.UpdatedAt = UtcNow;
        profile.UpdatedByUserId = userId;
        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        logger.LogInformation("Settlement company {CompanyId} of org {OrgId} saved by {UserId}", profile.Id, orgId, userId);
        return CompanyOf(profile, await db.Orgs.AsNoTracking().FirstAsync(o => o.Id == orgId, ct));
    }

    public async Task DeleteCompanyAsync(Guid orgId, Guid companyId, CancellationToken ct = default)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var profile = await db.OrgFiscalIssuerProfiles.FirstOrDefaultAsync(p => p.Id == companyId && p.OrgId == orgId && p.IsAdditionalEntity, ct) ?? throw CompanyNotFound();
        var used = await db.FiscalDocuments.AnyAsync(d => d.OrgId == orgId && d.IssuerProfileId == companyId, ct)
            || await db.OwnerPayouts.AnyAsync(p => p.OrgId == orgId && p.SlipIssuerProfileId == companyId, ct);
        if (used)
            throw new DomainConflictException(OwnerSettlementErrors.CompanyInUse, "OwnerSettlementCompanyInUse");

        await db.PropertyOwners.Where(o => o.OrgId == orgId && o.SlipIssuerProfileId == companyId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.SlipIssuerProfileId, (Guid?)null), ct);
        await db.PropertyOwners.Where(o => o.OrgId == orgId && o.InvoiceIssuerProfileId == companyId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.InvoiceIssuerProfileId, (Guid?)null), ct);
        await FiscalDelegationService.RevokeAsync(db, profile, "system", UtcNow, vatChanged: false, ct);
        db.OrgFiscalIssuerProfiles.Remove(profile);
        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        logger.LogInformation("Settlement company {CompanyId} of org {OrgId} removed", companyId, orgId);
    }

    public async Task<SettlementCompany> SetLogoAsync(Guid orgId, Guid companyId, byte[] content, string? userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var png = DocumentLogoReader.IsPng(content);
        if (content.Length > DocumentLogoReader.MaxBytes || (!png && !DocumentLogoReader.IsJpeg(content)))
            throw new DomainRuleException(OwnerSettlementErrors.LogoInvalid, "OwnerSettlementLogoInvalid");

        var profile = await db.OrgFiscalIssuerProfiles.FirstOrDefaultAsync(p => p.Id == companyId && p.OrgId == orgId && p.PropertyOwnerId == null, ct) ?? throw CompanyNotFound();
        var key = $"orgs/{orgId:N}/companies/{companyId:N}-{Guid.NewGuid():N}.{(png ? "png" : "jpg")}";
        using (var stream = new MemoryStream(content, writable: false))
            await storage.PutAsync(StorageBucket.Public, key, stream, png ? "image/png" : "image/jpeg", ct);

        var previous = profile.LogoUrl;
        profile.LogoUrl = storage.GetPublicUrl(key);
        profile.UpdatedAt = UtcNow;
        profile.UpdatedByUserId = userId;
        await db.SaveChangesAsync(ct);
        if (previous is not null && storage.TryGetPublicKey(previous) is { } old && old.StartsWith($"orgs/{orgId:N}/companies/", StringComparison.Ordinal))
            await storage.DeleteAsync(StorageBucket.Public, old, ct);

        logger.LogInformation("Logo of settlement company {CompanyId} of org {OrgId} replaced by {UserId}", companyId, orgId, userId);
        return CompanyOf(profile, await db.Orgs.AsNoTracking().FirstAsync(o => o.Id == orgId, ct));
    }

    public async Task<SettlementCounters> GetCountersAsync(Guid orgId, Guid companyId, int year, CancellationToken ct = default)
    {
        Require(year is >= 2000 and <= 2100, "year");
        var profile = await CompanyAsync(orgId, companyId, ct);
        var series = InvoiceSeriesOf(profile, year);
        return new SettlementCounters(
            companyId, year, await LastAsync(orgId, companyId, OwnerPayoutService.SlipSeries, ct), series, await LastAsync(orgId, companyId, series, ct));
    }

    /// <summary>
    /// Continues the numbering of the old software: the next payment slip and the next owner invoice of the year take the numbers given. A number already used, or
    /// below one, is refused: the sequence never goes back.
    /// </summary>
    public async Task<SettlementCounters> SetCountersAsync(Guid orgId, Guid companyId, SettlementCountersCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        Require(command.Year is >= 2000 and <= 2100, "year");
        Require(command.SlipNextNumber is null or > 0 and < 1_000_000_000, "slipNextNumber");
        Require(command.OwnerInvoiceNextNumber is null or > 0 and < 1_000_000_000, "ownerInvoiceNextNumber");
        var profile = await CompanyAsync(orgId, companyId, ct);

        if (command.SlipNextNumber is { } slip)
            await SetNextAsync(orgId, companyId, OwnerPayoutService.SlipSeries, slip, ct);
        if (command.OwnerInvoiceNextNumber is { } invoice)
            await SetNextAsync(orgId, companyId, InvoiceSeriesOf(profile, command.Year), invoice, ct);

        logger.LogInformation("Counters of settlement company {CompanyId} of org {OrgId} set for {Year}", companyId, orgId, command.Year);
        return await GetCountersAsync(orgId, companyId, command.Year, ct);
    }

    public async Task<OwnerCompanies> GetOwnerCompaniesAsync(Guid orgId, Guid ownerId, CancellationToken ct = default)
    {
        var owner = await db.PropertyOwners.AsNoTracking().Where(o => o.Id == ownerId && o.OrgId == orgId)
            .Select(o => new OwnerCompanies(o.SlipIssuerProfileId, o.InvoiceIssuerProfileId))
            .FirstOrDefaultAsync(ct);
        return owner ?? throw OwnerNotFound(ownerId);
    }

    public async Task<OwnerCompanies> SetOwnerCompaniesAsync(Guid orgId, Guid ownerId, OwnerCompanies command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var owner = await db.PropertyOwners.FirstOrDefaultAsync(o => o.Id == ownerId && o.OrgId == orgId, ct) ?? throw OwnerNotFound(ownerId);
        foreach (var id in new[] { command.SlipCompanyId, command.InvoiceCompanyId }.OfType<Guid>().Distinct())
        {
            if (!await db.OrgFiscalIssuerProfiles.AnyAsync(p => p.Id == id && p.OrgId == orgId && p.IsAdditionalEntity, ct))
                throw CompanyNotFound();
        }

        owner.SlipIssuerProfileId = command.SlipCompanyId;
        owner.InvoiceIssuerProfileId = command.InvoiceCompanyId;
        await db.SaveChangesAsync(ct);
        return new OwnerCompanies(owner.SlipIssuerProfileId, owner.InvoiceIssuerProfileId);
    }

    private async Task SetNextAsync(Guid orgId, Guid companyId, string series, int next, CancellationToken ct)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.FiscalNumbering, $"{orgId:N}:{companyId:N}:{series}"));
        var used = await LastAsync(orgId, companyId, series, ct);
        if (next - 1 < used)
            throw new DomainConflictException(OwnerSettlementErrors.CounterBelowUsed, "OwnerSettlementCounterBelowUsed", used + 1);

        var counter = await db.FiscalNumberSequences.FirstOrDefaultAsync(s => s.OrgId == orgId && s.IssuerProfileId == companyId && s.Series == series, ct);
        if (counter is null)
        {
            counter = new FiscalNumberSequence { OrgId = orgId, IssuerProfileId = companyId, Series = series };
            db.FiscalNumberSequences.Add(counter);
        }

        counter.LastNumber = next - 1;
        counter.UpdatedAt = UtcNow;
        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
    }

    private async Task<int> LastAsync(Guid orgId, Guid companyId, string series, CancellationToken ct)
    {
        var counter = await db.FiscalNumberSequences.AsNoTracking()
            .Where(s => s.OrgId == orgId && s.IssuerProfileId == companyId && s.Series == series)
            .Select(s => (int?)s.LastNumber)
            .FirstOrDefaultAsync(ct) ?? 0;
        var documents = await db.FiscalDocuments.AsNoTracking()
            .Where(d => d.OrgId == orgId && d.IssuerProfileId == companyId && d.Series == series && d.SequenceNumber != null)
            .MaxAsync(d => d.SequenceNumber, ct) ?? 0;
        var slips = series == OwnerPayoutService.SlipSeries
            ? await db.OwnerPayouts.AsNoTracking().Where(p => p.OrgId == orgId && p.SlipIssuerProfileId == companyId).MaxAsync(p => p.SlipNumber, ct) ?? 0
            : 0;
        return Math.Max(counter, Math.Max(documents, slips));
    }

    private static string InvoiceSeriesOf(OrgFiscalIssuerProfile profile, int year) =>
        FiscalNumberFormat.SeriesFor(profile.OwnerInvoiceSeries ?? OrgFiscalIssuerProfile.DefaultOwnerInvoiceSeries, new DateOnly(year, 1, 1));

    private async Task<OrgFiscalIssuerProfile> CompanyAsync(Guid orgId, Guid companyId, CancellationToken ct) =>
        await db.OrgFiscalIssuerProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == companyId && p.OrgId == orgId && p.PropertyOwnerId == null, ct)
        ?? throw CompanyNotFound();

    private void ApplyIdentity(OrgFiscalIssuerProfile profile, SettlementCompanyCommand command)
    {
        var country = Clean(command.CountryCode)?.ToUpperInvariant() ?? OrgFiscalIssuerProfile.DefaultCountryCode;
        Require(country.Length == 2 && country.All(char.IsAsciiLetterUpper), "countryCode");
        Require(command.DocumentRegime is null || Enum.IsDefined(command.DocumentRegime.Value), "documentRegime");
        Require(Fits(command.LegalName, OrgFiscalIssuerProfile.LegalNameMaxLength), "legalName");
        Require(Fits(command.VatNumber, OrgFiscalIssuerProfile.VatNumberMaxLength), "vatNumber");
        Require(Fits(command.FiscalCode, OrgFiscalIssuerProfile.FiscalCodeMaxLength), "fiscalCode");
        Require(Fits(command.SwissVatNumber, OrgFiscalIssuerProfile.SwissVatNumberMaxLength), "swissVatNumber");
        Require(Fits(command.AddressStreet, OrgFiscalIssuerProfile.AddressStreetMaxLength), "addressStreet");
        Require(Fits(command.AddressCivic, OrgFiscalIssuerProfile.AddressCivicMaxLength), "addressCivic");
        Require(Fits(command.PostalCode, OrgFiscalIssuerProfile.PostalCodeMaxLength), "postalCode");
        Require(Fits(command.City, OrgFiscalIssuerProfile.CityMaxLength), "city");
        Require(Fits(command.Province, OrgFiscalIssuerProfile.ProvinceMaxLength), "province");
        Require(Fits(command.FatturaPaRegimeCode, OrgFiscalIssuerProfile.FatturaPaRegimeCodeMaxLength), "fatturaPaRegimeCode");
        Require(Fits(command.IssuerSdiRecipientCode, OrgFiscalIssuerProfile.SdiRecipientCodeMaxLength), "issuerSdiRecipientCode");
        Require(Fits(command.IssuerPec, OrgFiscalIssuerProfile.PecMaxLength), "issuerPec");
        Require(Fits(command.Iban, OrgFiscalIssuerProfile.IbanMaxLength), "iban");
        Require(Fits(command.OwnerInvoiceSeries, OrgFiscalIssuerProfile.SeriesMaxLength), "ownerInvoiceSeries");

        profile.LegalName = Clean(command.LegalName);
        profile.CountryCode = country;
        profile.DocumentRegime = command.DocumentRegime;
        profile.VatNumber = Clean(command.VatNumber);
        profile.FiscalCode = Clean(command.FiscalCode)?.ToUpperInvariant();
        profile.SwissVatNumber = Clean(command.SwissVatNumber);
        profile.VatRegistered = command.VatRegistered;
        profile.AddressStreet = Clean(command.AddressStreet);
        profile.AddressCivic = Clean(command.AddressCivic);
        profile.PostalCode = Clean(command.PostalCode);
        profile.City = Clean(command.City);
        profile.Province = Clean(command.Province)?.ToUpperInvariant();
        profile.FatturaPaRegimeCode = Clean(command.FatturaPaRegimeCode)?.ToUpperInvariant();
        profile.IssuerSdiRecipientCode = Clean(command.IssuerSdiRecipientCode)?.ToUpperInvariant();
        profile.IssuerPec = Clean(command.IssuerPec);
        profile.Iban = Clean(command.Iban)?.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        profile.OwnerInvoiceSeries = Clean(command.OwnerInvoiceSeries);
    }

    private SettlementCompany CompanyOf(OrgFiscalIssuerProfile p, Org org)
    {
        var missing = p.IsAdditionalEntity
            ? OwnerIssuerProfileRules.MissingFields(
                p, taxRules.TryResolve(p.CountryCode, p.DocumentRegime, p.StayVatTreatment, p.CleaningFeeTreatment, DateOnly.FromDateTime(UtcNow))?.FatturaPaRegimeCode)
            : [];
        return new SettlementCompany(
            p.Id, !p.IsAdditionalEntity, p.IsAdditionalEntity ? p.LegalName : p.LegalName ?? org.LegalName ?? org.Name, p.CountryCode, p.DocumentRegime,
            p.IsAdditionalEntity ? p.VatNumber : org.PartitaIvaNumber, p.IsAdditionalEntity ? p.FiscalCode : org.FiscalCode, p.SwissVatNumber, p.VatRegistered,
            p.AddressStreet, p.AddressCivic, p.PostalCode, p.City, p.Province, p.FatturaPaRegimeCode, p.IssuerSdiRecipientCode, p.IssuerPec, p.Iban, p.Bic,
            p.LogoUrl ?? (p.IsAdditionalEntity ? null : org.LogoUrl), p.OwnerInvoiceSeries ?? OrgFiscalIssuerProfile.DefaultOwnerInvoiceSeries, p.OwnerInvoiceNumberDigits,
            p.OwnerInvoiceSeriesPlacement, missing);
    }

    internal static void ApplyRule(PropertySettlementRule row, SettlementRuleModel m, DateTime now, string? userId, int order)
    {
        row.SortOrder = order;
        row.Channels = SettlementChannels.Format(m.Channels);
        row.ValidFrom = m.ValidFrom;
        row.ValidTo = m.ValidTo;
        row.DateReference = m.DateReference;
        row.ManagerPercent = m.ManagerPercent;
        row.Priority = m.Priority;
        row.MinNights = m.MinNights;
        row.MaxNights = m.MaxNights;
        row.MinimumFee = m.MinimumFee;
        row.MaximumFee = m.MaximumFee;
        row.ApplyDocumentRouting = m.ApplyDocumentRouting;
        row.PercentBase = m.PercentBase;
        row.DeductChannelCommission = m.DeductChannelCommission;
        row.DeductVat = m.DeductVat;
        row.StayVatPercent = m.StayVatPercent;
        row.CommissionsBorneBy = m.CommissionsBorneBy;
        row.WithholdingOnCommissions = m.WithholdingOnCommissions;
        row.CedolareSecca = m.CedolareSecca;
        row.SplitFeesInReceipt = m.SplitFeesInReceipt;
        row.CleaningIn = m.CleaningIn;
        row.ExtrasIn = m.ExtrasIn;
        row.TouristTaxIn = m.TouristTaxIn;
        row.CommissionsIn = m.CommissionsIn;
        row.ChannelCommissionVatPercent = m.ChannelCommissionVatPercent;
        row.UpdatedAt = now;
        row.UpdatedByUserId = userId;
    }

    internal static void ApplyItem(PropertyBookingRevenueItem row, RevenueItemModel m, DateTime now)
    {
        row.Name = m.Name.Trim();
        row.Amount = m.Amount;
        row.VatPercent = m.VatPercent;
        row.Frequency = m.Frequency;
        row.GuestBasis = m.GuestBasis;
        row.IncludeIn = m.IncludeIn;
        row.WithholdingTreatment = m.WithholdingTreatment;
        row.IncludeInManagerPercent = m.IncludeInManagerPercent;
        row.Channels = SettlementChannels.Format(m.Channels);
        row.DateReference = m.DateReference;
        row.ValidFrom = m.ValidFrom;
        row.ValidTo = m.ValidTo;
        row.UpdatedAt = now;
    }

    internal static void ApplyCharge(OwnerPercentCharge row, PercentChargeModel m, DateTime now, int order)
    {
        row.Description = m.Description.Trim();
        row.Percent = m.Percent;
        row.Basis = m.Basis;
        row.OnStay = m.OnStay;
        row.OnCommissions = m.OnCommissions;
        row.OnCleaning = m.OnCleaning;
        row.VatPercent = m.VatPercent;
        row.PercentIncludesVat = m.PercentIncludesVat;
        row.AmountPerBooking = m.AmountPerBooking;
        row.Account = string.IsNullOrWhiteSpace(m.Account) ? null : m.Account.Trim();
        row.Channels = SettlementChannels.Format(m.Channels);
        row.DateReference = m.DateReference;
        row.ValidFrom = m.ValidFrom;
        row.ValidTo = m.ValidTo;
        row.SortOrder = order;
        row.UpdatedAt = now;
    }

    internal static void ApplyCommission(PropertyChannelCommission row, ChannelCommissionModel m)
    {
        row.Channel = m.Channel;
        row.Percent = m.Percent;
        row.ValidFrom = m.ValidFrom;
        row.ValidTo = m.ValidTo;
    }

    internal static void Validate(PropertySettlementSettings settings)
    {
        Require(settings.Rules is not null && settings.Rules.Count <= MaxRows, "rules");
        Require(settings.RevenueItems is not null && settings.RevenueItems.Count <= MaxRows, "revenueItems");
        Require(settings.PercentCharges is not null && settings.PercentCharges.Count <= MaxRows, "percentCharges");
        Require(settings.ChannelCommissions is not null && settings.ChannelCommissions.Count <= MaxRows, "channelCommissions");

        static bool UniqueIds(IEnumerable<Guid?> ids) => ids.Where(id => id.HasValue).Distinct().Count() == ids.Count(id => id.HasValue);
        Require(UniqueIds(settings.Rules!.Select(r => r.Id)), "rules");
        Require(UniqueIds(settings.RevenueItems!.Select(r => r.Id)), "revenueItems");
        Require(UniqueIds(settings.PercentCharges!.Select(r => r.Id)), "percentCharges");
        Require(UniqueIds(settings.ChannelCommissions!.Select(r => r.Id)), "channelCommissions");

        foreach (var r in settings.Rules!)
        {
            Period(r.ValidFrom, r.ValidTo, "rules");
            Channels(r.Channels, "rules");
            Require(Percent(r.ManagerPercent) && (r.StayVatPercent is null || Percent(r.StayVatPercent.Value)) && Percent(r.ChannelCommissionVatPercent), "rules");
            Require(r.Priority is >= 0 and <= 999, "rules");
            Require((r.MinNights is null or >= 1 and <= 36500) && (r.MaxNights is null or >= 1 and <= 36500)
                && !(r.MinNights > r.MaxNights), "rules");
            Require(ValidFee(r.MinimumFee) && ValidFee(r.MaximumFee) && !(r.MinimumFee > r.MaximumFee), "rules");
            Require(r.DeductVat == false || r.StayVatPercent is not null, "rules");
            Require(Enum.IsDefined(r.DateReference) && Enum.IsDefined(r.PercentBase) && Enum.IsDefined(r.CommissionsBorneBy) && Enum.IsDefined(r.WithholdingOnCommissions)
                && Enum.IsDefined(r.CleaningIn) && Enum.IsDefined(r.ExtrasIn) && Enum.IsDefined(r.TouristTaxIn) && Enum.IsDefined(r.CommissionsIn), "rules");
        }

        foreach (var i in settings.RevenueItems!)
        {
            Period(i.ValidFrom, i.ValidTo, "revenueItems");
            Channels(i.Channels, "revenueItems");
            Require(!string.IsNullOrWhiteSpace(i.Name) && i.Name.Trim().Length <= PropertyBookingRevenueItem.NameMaxLength, "revenueItems");
            Require(Money(i.Amount) && i.Amount >= 0m && Percent(i.VatPercent), "revenueItems");
            Require(Enum.IsDefined(i.Frequency) && Enum.IsDefined(i.GuestBasis) && Enum.IsDefined(i.IncludeIn) && Enum.IsDefined(i.WithholdingTreatment)
                && Enum.IsDefined(i.DateReference), "revenueItems");
        }

        foreach (var c in settings.PercentCharges!)
        {
            Period(c.ValidFrom, c.ValidTo, "percentCharges");
            Channels(c.Channels, "percentCharges");
            Require(!string.IsNullOrWhiteSpace(c.Description) && c.Description.Trim().Length <= OwnerPercentCharge.DescriptionMaxLength, "percentCharges");
            Require(Percent(c.Percent) && Percent(c.VatPercent) && decimal.Round(c.VatPercent, 2) == c.VatPercent && (c.AmountPerBooking is null || (Money(c.AmountPerBooking.Value) && c.AmountPerBooking >= 0m)), "percentCharges");
            Require(c.OnStay || c.OnCommissions || c.OnCleaning || c.AmountPerBooking is > 0m, "percentCharges");
            Require(c.Account is null || c.Account.Trim().Length <= OwnerPercentCharge.AccountMaxLength, "percentCharges");
            Require(Enum.IsDefined(c.DateReference) && Enum.IsDefined(c.Basis), "percentCharges");
        }

        foreach (var c in settings.ChannelCommissions!)
        {
            Period(c.ValidFrom, c.ValidTo, "channelCommissions");
            Require(Enum.IsDefined(c.Channel) && Percent(c.Percent), "channelCommissions");
        }

        Require(settings.ChannelCommissions!.Select(c => (c.Channel, c.ValidFrom)).Distinct().Count() == settings.ChannelCommissions!.Count, "channelCommissions");
    }

    private static void Sync<TRow, TModel>(
        List<TRow> rows, Func<TRow, Guid> rowId, IReadOnlyList<TModel> models, Func<TModel, Guid?> idOf, DbSet<TRow> set, Func<TRow> create, Action<TRow, TModel> apply)
        where TRow : class
    {
        var byId = rows.ToDictionary(rowId);
        var kept = new HashSet<Guid>();
        foreach (var model in models)
        {
            TRow row;
            if (idOf(model) is { } id && byId.TryGetValue(id, out var existing) && kept.Add(id))
            {
                row = existing;
            }
            else
            {
                row = create();
                set.Add(row);
            }

            apply(row, model);
        }

        foreach (var (id, row) in byId)
        {
            if (!kept.Contains(id))
                set.Remove(row);
        }
    }

    private static void Period(DateOnly from, DateOnly? to, string field) => Require(from != default && (to is null || to >= from), field);

    private static void Channels(IReadOnlyList<SettlementChannel>? channels, string field) =>
        Require(channels is { Count: > 0 } && channels.All(Enum.IsDefined) && channels.Distinct().Count() == channels.Count, field);

    private static bool Percent(decimal value) => value is >= 0m and <= 100m && decimal.Round(value, 4) == value;

    private static bool ValidFee(decimal? value) => value is null || (value >= 0m && Money(value.Value));

    private static bool Money(decimal value) => value < 1_000_000m && decimal.Round(value, 2) == value;

    private static bool Fits(string? value, int max) => value is null || value.Trim().Length <= max;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void Require(bool ok, string field)
    {
        if (!ok)
        {
            throw new DomainRuleException(OwnerSettlementErrors.Invalid, "OwnerSettlementInvalid")
            {
                Extensions = new Dictionary<string, object?> { ["field"] = field },
            };
        }
    }

    private async Task RequirePropertyAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        if (!await db.Properties.AsNoTracking().AnyAsync(p => p.Id == propertyId && p.OrgId == orgId, ct))
            throw new NotFoundException($"Property {propertyId} was not found") { Code = "property_not_found", MessageKey = "PropertyNotFound" };
    }

    private static NotFoundException CompanyNotFound() =>
        new("The company was not found") { Code = OwnerSettlementErrors.CompanyNotFound, MessageKey = "OwnerSettlementCompanyNotFound" };

    private static NotFoundException OwnerNotFound(Guid ownerId) =>
        new($"Owner {ownerId} was not found") { Code = OwnerFiscalErrors.OwnerNotFound, MessageKey = "OwnerNotFound" };
}
