using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IWelcomeConsentService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>The order of the checks</b> is the one a person meets them in: the link, the declaration of age, the channels, the address of each
/// channel, the consent text (configured, then current). Nothing is written before all of them pass.</item>
/// <item><b>What is used</b>: only what the guest consented to. The e-mail address is used when the e-mail box is ticked, the phone number when
/// the WhatsApp box is ticked; an address typed and not consented to is neither stored nor hashed.</item>
/// <item><b>The lead profile</b> holds no stay and no guest: it is found through the keyed e-mail contact (or the phone key), else made empty,
/// and the property of the link is added to the properties it is linked to without a booking, so that the host of that property sees it
/// (HostScope), also after a later booking of the same person elsewhere. The form is anonymous, so what it says only enriches a profile made of
/// what such forms said (<see cref="CrmLeadProfiles"/>): a profile with a guest or with a line of an imported list keeps its properties and its
/// phone key. The property of the link becomes the source of a contact the form made or whose consent it recorded, never of an address already there.</item>
/// <item><b>Never weaker than what is there</b>: the consent of the form is put only on a contact with no basis beyond the service messages
/// (<see cref="CrmContactRules.AnonymousConsentMayApply"/>), and its e-mail never takes the last send of the double opt-in.</item>
/// <item><b>Same answer, nothing lifted</b>: the outcome of the double opt-in (<see cref="IMarketingConfirmationService"/>) is not looked at, so
/// a suppressed or confirmed address gets the same answer as a new one; the consent contact service never clears a suppression.</item>
/// <item><b>Tenant</b>: the org is the one of the link. The logs carry ids only, never an address or a number.</item>
/// </list>
/// </remarks>
public class WelcomeConsentService(
    AppDbContext db,
    IGuestMatchingService matching,
    ICrmContactService contacts,
    IMarketingConfirmationService confirmation,
    ICrmContactIndex contactIndex,
    IOptions<GdprOptions> gdprOptions,
    IOptions<CrmOptions> crmOptions,
    TimeProvider timeProvider,
    IConfiguration configuration,
    ILogger<WelcomeConsentService> logger) : IWelcomeConsentService
{
    public async Task<WelcomePage?> GetPageAsync(string token, CancellationToken cancellationToken = default)
    {
        var target = await FindAsync(token, cancellationToken);
        return target is null
            ? null
            : new WelcomePage(target.OrgName, target.PropertyName, GdprOptions.Normalize(gdprOptions.Value.MarketingConsentVersion));
    }

    public async Task SubmitAsync(
        string token,
        WelcomeConsentInput input,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var target = await FindAsync(token, cancellationToken)
            ?? throw new NotFoundException("Welcome link not found")
            {
                Code = WelcomeConsentErrorCodes.LinkInvalid,
                MessageKey = "WelcomeLinkInvalid",
            };

        if (!input.AdultConfirmed)
            throw new DomainRuleException(WelcomeConsentErrorCodes.AdultRequired, "WelcomeAdultRequired");

        if (!input.ConsentEmail && !input.ConsentWhatsApp)
            throw new DomainRuleException(WelcomeConsentErrorCodes.ChannelRequired, "WelcomeChannelRequired");

        string? email = null;
        if (input.ConsentEmail && !CrmNormalizer.TryNormalizeEmail(input.Email, out email))
            throw new DomainRuleException(WelcomeConsentErrorCodes.EmailInvalid, "WelcomeEmailInvalid");

        string? phone = null;
        if (input.ConsentWhatsApp)
        {
            phone = CrmNormalizer.NormalizePhone(input.Phone, crmOptions.Value.DefaultCallingCode)
                ?? throw new DomainRuleException(WelcomeConsentErrorCodes.PhoneInvalid, "WelcomePhoneInvalid");
        }

        var version = GdprOptions.Normalize(gdprOptions.Value.MarketingConsentVersion);
        if (version is null || !contactIndex.IsConfigured)
            throw new DomainRuleException(WelcomeConsentErrorCodes.ConsentUnavailable, "WelcomeConsentUnavailable");

        if (!string.Equals(GdprOptions.Normalize(input.ConsentVersion), version, StringComparison.Ordinal))
            throw new DomainConflictException(WelcomeConsentErrorCodes.ConsentOutdated, "WelcomeConsentOutdated");

        var language = string.Equals(input.Language?.Trim(), "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it";
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var evidenceIp = string.IsNullOrWhiteSpace(ipAddress) ? null : ipAddress;

        var profile = await matching.FindOrCreateLeadProfileAsync(target.OrgId, email, phone, null, language, cancellationToken);
        if (await CrmLeadProfiles.IsAnonymousLeadAsync(db, profile, cancellationToken))
            await AddPropertyAsync(profile, target.PropertyId, now, cancellationToken);

        GuestContact? emailContact = null;
        if (email is not null)
        {
            emailContact = await contacts.RecordConsentAsync(
                new CrmConsentInput(
                    target.OrgId,
                    GuestContactChannel.Email,
                    email,
                    GuestContactOrigin.WelcomePage,
                    version,
                    GuestConsentSource.WelcomePage,
                    evidenceIp,
                    now,
                    language,
                    GuestCrmProfileId: profile.Id,
                    PropertyId: target.PropertyId,
                    Anonymous: true),
                cancellationToken);
        }

        if (phone is not null)
        {
            await contacts.RecordConsentAsync(
                new CrmConsentInput(
                    target.OrgId,
                    GuestContactChannel.WhatsApp,
                    phone,
                    GuestContactOrigin.WelcomePage,
                    version,
                    GuestConsentSource.WelcomePage,
                    evidenceIp,
                    now,
                    language,
                    GuestCrmProfileId: profile.Id,
                    PropertyId: target.PropertyId,
                    Anonymous: true),
                cancellationToken);
        }

        if (emailContact is not null)
            _ = await confirmation.SendConfirmationAsync(target.OrgId, emailContact.Id, MarketingConfirmationTrigger.PublicForm, cancellationToken);

        logger.LogInformation(
            "Welcome page consent recorded for property {PropertyId} of org {OrgId} (profile {ProfileId})",
            target.PropertyId,
            target.OrgId,
            profile.Id);
    }

    private async Task<WelcomeTarget?> FindAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > PropertyWelcomeLink.TokenMaxLength)
            return null;

        var link = await db.PropertyWelcomeLinks.AsNoTracking()
            .Where(l => l.Token == token && l.RevokedAt == null)
            .Select(l => new { l.OrgId, l.PropertyId })
            .FirstOrDefaultAsync(cancellationToken);
        if (link is null)
            return null;

        var property = await db.Properties.AsNoTracking()
            .Where(p => p.Id == link.PropertyId && p.OrgId == link.OrgId)
            .Select(p => new { p.Name })
            .FirstOrDefaultAsync(cancellationToken);
        var org = await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == link.OrgId, cancellationToken);
        if (property is null || org is null || !CommercialEntitlements.CanCollectWelcomeConsents(org, configuration))
            return null;

        return new WelcomeTarget(
            link.OrgId,
            link.PropertyId,
            string.IsNullOrWhiteSpace(org.DisplayName) ? org.Name : org.DisplayName,
            property.Name);
    }

    /// <summary>
    /// Adds the property of the link to the properties of the profile, so that the host of that property sees the lead; also to the properties
    /// linked without a booking, which the recompute from the bookings keeps.
    /// </summary>
    private async Task AddPropertyAsync(GuestCrmProfile profile, Guid propertyId, DateTime now, CancellationToken cancellationToken)
    {
        var properties = CrmProfileAggregates.AddId(profile.PropertyIdsJson, propertyId);
        var linked = CrmProfileAggregates.AddId(profile.LinkedPropertyIdsJson, propertyId);
        if (string.Equals(properties, profile.PropertyIdsJson, StringComparison.Ordinal)
            && string.Equals(linked, profile.LinkedPropertyIdsJson, StringComparison.Ordinal))
            return;

        profile.PropertyIdsJson = properties;
        profile.LinkedPropertyIdsJson = linked;
        profile.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }

    private sealed record WelcomeTarget(Guid OrgId, Guid PropertyId, string OrgName, string PropertyName);
}
