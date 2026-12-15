using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public class OnboardingService(
    AppDbContext db,
    ILegalDocumentService legalDocumentService,
    IUserAuthorizationCache authorizationCache,
    IHostOnboardingGate hostOnboardingGate,
    PublicSiteLinks publicSiteLinks,
    IConfiguration? configuration = null) : IOnboardingService
{
    public (bool Success, ConsentValidationError? Error) ValidateConsents(
        OnboardingConsentsInput? consents,
        bool requireConsents)
    {
        if (consents is null)
        {
            if (requireConsents)
                return (false, new ConsentValidationError(ConsentValidationErrorType.Incomplete, "ConsentsIncomplete"));

            return (true, null);
        }

        var stale = ValidateVersions(consents);
        if (stale.Length > 0)
            return (false, new ConsentValidationError(ConsentValidationErrorType.StaleVersion, "ConsentsStale", stale));

        if (!consents.TosAccepted || !consents.PrivacyAccepted || !consents.DpaAccepted || !consents.SubprocessorsAcknowledged)
            return (false, new ConsentValidationError(ConsentValidationErrorType.Incomplete, "ConsentsIncomplete"));

        return (true, null);
    }

    public async Task<(bool Success, ConsentValidationError? Error, bool ConsentsRecorded)> ValidateAndRecordConsentsAsync(
        string userId,
        Guid orgId,
        OnboardingConsentsInput? consents,
        bool requireConsents,
        string? clientIpAddress,
        CancellationToken cancellationToken)
    {
        var (success, error) = ValidateConsents(consents, requireConsents);
        if (!success)
            return (false, error, false);

        if (consents is null)
            return (true, null, false);

        var now = DateTime.UtcNow;
        var records = new List<ConsentRecord>
        {
            new() { UserId = userId, OrgId = orgId, Type = ConsentType.Tos, Version = consents.TosVersion, IpAddress = clientIpAddress, RecordedAt = now },
            new() { UserId = userId, OrgId = orgId, Type = ConsentType.Privacy, Version = consents.PrivacyVersion, IpAddress = clientIpAddress, RecordedAt = now },
            new() { UserId = userId, OrgId = orgId, Type = ConsentType.Dpa, Version = consents.DpaVersion, IpAddress = clientIpAddress, RecordedAt = now },
            new() { UserId = userId, OrgId = orgId, Type = ConsentType.SubprocessorsAck, Version = consents.SubprocessorsVersion, IpAddress = clientIpAddress, RecordedAt = now },
        };

        if (consents.MarketingOptIn == true)
        {
            records.Add(new ConsentRecord
            {
                UserId = userId,
                OrgId = orgId,
                Type = ConsentType.Marketing,
                Version = consents.TosVersion,
                IpAddress = clientIpAddress,
                RecordedAt = now,
            });
        }

        db.ConsentRecords.AddRange(records);
        await db.SaveChangesAsync(cancellationToken);
        authorizationCache.Invalidate(userId);
        return (true, null, true);
    }

    public async Task<OnboardingActivationStatus> GetActivationStatusAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null)
            return ActivationChecklist.Build(new ActivationFacts(false, false, false, null, ActivationPropertyFacts.None, false, false));

        var roleChosen = user.RentalType.HasValue;
        var orgProvisioned = user.OrgId.HasValue;
        var orgId = user.OrgId;

        // "Onboarding completed" and "current consents" come from the host onboarding gate itself, not from a second
        // computation of the same rule: the account step and the gate that sends a user to /onboarding (and decides
        // between a plain update and the consents step) can never disagree, so a step shown as "todo" is always one the
        // wizard can finish. The gate reads Terms, Privacy and the DPA of the host org; the subprocessors
        // acknowledgement is collected but does not block the host contexts.
        var onboarding = await hostOnboardingGate.GetStatusAsync(userId, cancellationToken);
        var consentsAccepted = onboarding.ConsentsAccepted;

        Org? org = null;
        if (orgId.HasValue)
        {
            org = await db.Orgs.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == orgId, cancellationToken);
        }

        var properties = org is null
            ? ActivationPropertyFacts.None
            : await LoadPropertyFactsAsync(org.Id, cancellationToken);

        var firstBookingTaken = orgId.HasValue && await db.Bookings.IgnoreQueryFilters()
            .AnyAsync(
                b => b.OrgId == orgId
                     && b.Status == BookingStatus.Confirmed
                     && b.Source == BookingSource.Direct,
                cancellationToken);

        var access = CommercialEntitlements.Resolve(org, configuration ?? new ConfigurationBuilder().Build());
        var status = ActivationChecklist.Build(new ActivationFacts(
            roleChosen, orgProvisioned, consentsAccepted, org, properties, firstBookingTaken,
            onboarding.OnboardingCompleted, DirectBooking: !access.Active || access.Modules.Contains("direct-booking")));

        if (status.SitePublished && org is not null && !string.IsNullOrWhiteSpace(org.Slug))
            return status with { PublicBookingUrl = publicSiteLinks.TryPublicPage($"/book/{Uri.EscapeDataString(org.Slug)}") };

        return status;
    }

    public Task<bool> OrgHasPropertiesAsync(Guid orgId, CancellationToken cancellationToken) =>
        db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .AnyAsync(p => p.OrgId == orgId, cancellationToken);

    /// <summary>
    /// Counts the org's properties for the checklist. Tenant filter only is lifted (PC-05): a soft-deleted property no
    /// longer counts as created, published or with a CIN. "Published" is <see cref="PublicListing.IsPublished"/> itself,
    /// evaluated by the database, so the checklist cannot drift from what the public site shows. The checklist is the
    /// short-rent one (booking site, CIN, payments), so only the short-rent properties count (PM-01): a property in
    /// long-term mode is neither "created", nor "without a CIN", nor waiting for the compliance activation. Internal for
    /// the tests.
    /// </summary>
    internal async Task<ActivationPropertyFacts> LoadPropertyFactsAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var ofOrg = db.Properties.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(PropertyRentalModeRules.IsShortRent)
            .Where(p => p.OrgId == orgId);

        var published = await ofOrg.Where(PublicListing.IsPublished).CountAsync(cancellationToken);
        var rows = await ofOrg
            .Select(p => new { p.IsActive, p.IsPaused, p.ComplianceStatus, p.CinCode, p.Country })
            .ToListAsync(cancellationToken);
        var owingCin = rows.Where(r => CinFormat.IsRequiredForCountry(r.Country)).ToList();

        return new ActivationPropertyFacts(
            rows.Count,
            owingCin.Count(r => CinFormat.IsValid(r.CinCode)),
            published,
            rows.Count(r => r.IsActive && r.IsPaused && r.ComplianceStatus == PropertyComplianceStatus.Active),
            rows.Count(r => r.IsActive && r.ComplianceStatus != PropertyComplianceStatus.Active),
            owingCin.Count);
    }

    private string[] ValidateVersions(OnboardingConsentsInput consents)
    {
        var stale = new List<string>();
        var tos = legalDocumentService.GetTos();
        var privacy = legalDocumentService.GetPrivacy();
        var dpa = legalDocumentService.GetDpa();
        var subprocessors = legalDocumentService.GetSubprocessors();

        if (consents.TosVersion != tos.Version) stale.Add("tos");
        if (consents.PrivacyVersion != privacy.Version) stale.Add("privacy");
        if (consents.DpaVersion != dpa.Version) stale.Add("dpa");
        if (consents.SubprocessorsVersion != subprocessors.Version) stale.Add("subprocessors");

        return stale.ToArray();
    }
}
