using Casazen.Core.GuestPortal;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IGuestMarketingPreferencesService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>Which contacts are the guest's</b>: the contacts of the org on the channel that the guest's record of the booking gave
/// (<see cref="GuestContact.GuestId"/>) or that have the keyed hash of the address or of the phone number of the booking. Of those, the one the
/// guest acted on counts first: an active consent, then an active soft opt-in, then an opt-out, then service only.</item>
/// <item><b>Validation before writing</b>: the version of the consent text, the address and the number are checked for the whole request before
/// anything is stored, so a request that fails changes nothing.</item>
/// <item><b>Idempotent</b>: the same consent again, on the same text, adds nothing to the privacy history. A consent given here sends no
/// confirmation e-mail: the page is the private link of the booking, so the address reaches the campaigns on it
/// (<see cref="CrmContactRules.MarketableEmail"/>). Only an address that still waits for the double opt-in for another reason (it came from an
/// anonymous source first) can have it sent again, with <see cref="ResendConfirmationAsync"/> and its limits.</item>
/// <item><b>Final opt-out</b>: turning a channel off suppresses every open contact of the guest on it (source <c>unsubscribe</c>, consent source
/// <see cref="GuestConsentSource.GuestPage"/>); an e-mail address that is no contact yet is made one and suppressed, so a notice or a booking that
/// comes later cannot make it reachable. Turning it on again stores the consent and lifts nothing.</item>
/// </list>
/// </remarks>
public class GuestMarketingPreferencesService(
    IGuestSessionService sessions,
    AppDbContext db,
    ICrmContactService contacts,
    ICrmContactIndex contactIndex,
    IMarketingConfirmationService confirmation,
    IOptions<GdprOptions> gdprOptions,
    IOptions<CrmOptions> crmOptions,
    TimeProvider timeProvider,
    ILogger<GuestMarketingPreferencesService> logger) : IGuestMarketingPreferencesService, IPortalMarketingPreferences
{
    private const string WithdrawalSource = "unsubscribe";

    public async Task<GuestMarketingPreferences> GetAsync(
        GuestSessionTicket ticket,
        string bookingCode,
        CancellationToken cancellationToken = default)
    {
        var booking = await sessions.FindBookingAsync(ticket, bookingCode, cancellationToken);
        return await ViewAsync(booking, cancellationToken);
    }

    public async Task<GuestMarketingPreferences> SetAsync(
        GuestSessionTicket ticket,
        string bookingCode,
        GuestMarketingChange change,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        var booking = await sessions.FindBookingAsync(ticket, bookingCode, cancellationToken);
        return await UpdateAsync(booking, change, ipAddress, cancellationToken);
    }

    public async Task<GuestMarketingPreferences> GetAsync(PortalContext portal, CancellationToken ct) =>
        await ViewAsync(await PortalBookingAsync(portal, ct), ct);

    public async Task<GuestMarketingPreferences> SetAsync(PortalContext portal, GuestMarketingChange change, string? ipAddress, CancellationToken ct) =>
        await UpdateAsync(await PortalBookingAsync(portal, ct), change, ipAddress, ct);

    private async Task<GuestMarketingPreferences> UpdateAsync(
        Booking booking, GuestMarketingChange change, string? ipAddress, CancellationToken cancellationToken)
    {

        var enableEmail = change.Email is { Enabled: true };
        var enableWhatsApp = change.WhatsApp is { Enabled: true };
        var disableEmail = change.Email is { Enabled: false };
        var disableWhatsApp = change.WhatsApp is { Enabled: false };
        if (!enableEmail && !enableWhatsApp && !disableEmail && !disableWhatsApp)
            return await ViewAsync(booking, cancellationToken);

        var version = GdprOptions.Normalize(gdprOptions.Value.MarketingConsentVersion);
        if (enableEmail || enableWhatsApp)
        {
            if (version is null)
                throw new DomainRuleException(GuestMarketingErrorCodes.ConsentUnavailable, "GuestMarketingConsentUnavailable");

            if (!string.Equals(GdprOptions.Normalize(change.ConsentVersion), version, StringComparison.Ordinal))
                throw new DomainConflictException(GuestMarketingErrorCodes.ConsentOutdated, "GuestMarketingConsentOutdated");
        }

        // Without the key of the contact index nothing can be stored or suppressed: say so instead of pretending the choice was kept.
        if (!contactIndex.IsConfigured)
            throw new DomainRuleException(GuestMarketingErrorCodes.ConsentUnavailable, "GuestMarketingConsentUnavailable");

        var address = enableEmail ? ResolveAddress(booking, change.Email?.Address) : null;
        var phone = enableWhatsApp ? ResolvePhone(booking, change.WhatsApp?.Phone) : null;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var language = LanguageOf(booking, change.Language);
        var displayName = $"{booking.Guest.FirstName} {booking.Guest.LastName}".Trim();

        if (disableEmail)
            await WithdrawAsync(booking, GuestContactChannel.Email, displayName, language, cancellationToken);

        if (disableWhatsApp)
            await WithdrawAsync(booking, GuestContactChannel.WhatsApp, displayName, language, cancellationToken);

        if (address is not null)
            await ConsentAsync(booking, GuestContactChannel.Email, address, version!, ipAddress, now, language, displayName, cancellationToken);

        if (phone is not null)
            await ConsentAsync(booking, GuestContactChannel.WhatsApp, phone, version!, ipAddress, now, language, displayName, cancellationToken);

        logger.LogInformation("The guest of booking {BookingId} changed the marketing choices of the guest page", booking.Id);
        return await ViewAsync(booking, cancellationToken);
    }

    public async Task<MarketingConfirmationSendOutcome> ResendConfirmationAsync(
        GuestSessionTicket ticket,
        string bookingCode,
        CancellationToken cancellationToken = default)
    {
        var booking = await sessions.FindBookingAsync(ticket, bookingCode, cancellationToken);
        return await ResendAsync(booking, cancellationToken);
    }

    public async Task<MarketingConfirmationSendOutcome> ResendAsync(PortalContext portal, CancellationToken ct) =>
        await ResendAsync(await PortalBookingAsync(portal, ct), ct);

    private async Task<Booking> PortalBookingAsync(PortalContext portal, CancellationToken ct) =>
        await db.Bookings.AsNoTracking().Include(b => b.Guest).Include(b => b.Org)
            .SingleOrDefaultAsync(b => b.Id == portal.BookingId && b.OrgId == portal.OrgId
                && b.PropertyId == portal.PropertyId && b.Guest.DataAnonymizedDate == null, ct)
        ?? throw GuestAccountBookings.NotFound();

    private async Task<MarketingConfirmationSendOutcome> ResendAsync(Booking booking, CancellationToken cancellationToken)
    {
        var channels = await ReadAsync(booking, cancellationToken);
        var pending = channels.Email
            .Where(contact => StateOf(contact) == GuestMarketingStates.Pending)
            .OrderByDescending(contact => contact.UpdatedAt)
            .FirstOrDefault();

        return pending is null
            ? MarketingConfirmationSendOutcome.NotRequired
            : await confirmation.SendConfirmationAsync(booking.OrgId, pending.Id, cancellationToken);
    }

    private async Task<GuestMarketingPreferences> ViewAsync(Booking booking, CancellationToken cancellationToken)
    {
        var channels = await ReadAsync(booking, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var email = Pick(channels.Email);
        var emailState = StateOf(email);
        var maskedAddress = email is not null
            ? MarketingContactMasks.Email(email.Value)
            : channels.BookingAddressIsReal && channels.BookingAddress is { } bookingAddress ? MarketingContactMasks.Email(bookingAddress) : null;
        var canResend = email is not null
            && emailState == GuestMarketingStates.Pending
            && email.ConfirmationSentCount < crmOptions.Value.ConfirmationMaxSends
            && (email.ConfirmationSentAt is not { } sentAt || now - sentAt >= MarketingConfirmationService.MinimumInterval);

        var whatsApp = Pick(channels.WhatsApp);
        var maskedPhone = whatsApp is not null
            ? MarketingContactMasks.Phone(whatsApp.Value)
            : channels.BookingPhone is { } bookingPhone ? MarketingContactMasks.Phone(bookingPhone) : null;

        return new GuestMarketingPreferences(
            GdprOptions.Normalize(gdprOptions.Value.MarketingConsentVersion),
            GdprOptions.Normalize(gdprOptions.Value.SoftOptInNoticeVersion),
            new GuestMarketingEmailChoice(emailState, maskedAddress, canResend),
            new GuestMarketingWhatsAppChoice(StateOf(whatsApp), maskedPhone));
    }

    private async Task<GuestChannels> ReadAsync(Booking booking, CancellationToken cancellationToken)
    {
        var guest = booking.Guest;
        var settings = crmOptions.Value;
        var address = CrmNormalizer.TryNormalizeEmail(guest.Email, out var normalizedAddress) ? normalizedAddress : null;
        var addressIsReal = address is not null && !OtaForwardAddress.IsForward(address, booking.Source, settings.OtaForwardDomains);
        var phone = CrmNormalizer.NormalizePhone(guest.PhoneNumber, settings.DefaultCallingCode);

        List<GuestContact> email = [];
        List<GuestContact> whatsApp = [];
        if (contactIndex.IsConfigured)
        {
            var orgId = booking.OrgId;
            var guestId = guest.Id;
            var addressHash = address is null ? null : contactIndex.Hash(address);
            var phoneHash = phone is null ? null : contactIndex.Hash(phone);
            var found = await db.GuestContacts.AsNoTracking()
                .Where(c => c.OrgId == orgId
                    && ((c.Channel == GuestContactChannel.Email && (c.GuestId == guestId || (addressHash != null && c.ValueHash == addressHash)))
                        || (c.Channel == GuestContactChannel.WhatsApp && (c.GuestId == guestId || (phoneHash != null && c.ValueHash == phoneHash)))))
                .ToListAsync(cancellationToken);
            email = found.Where(c => c.Channel == GuestContactChannel.Email).ToList();
            whatsApp = found.Where(c => c.Channel == GuestContactChannel.WhatsApp).ToList();
        }

        return new GuestChannels(email, whatsApp, address, addressIsReal, phone);
    }

    private static GuestContact? Pick(IReadOnlyList<GuestContact> candidates) =>
        candidates.OrderBy(Rank).ThenByDescending(contact => contact.UpdatedAt).FirstOrDefault();

    private static int Rank(GuestContact contact)
    {
        if (contact.IsSuppressed)
            return 2;

        return contact.LegalBasis switch
        {
            GuestContactLegalBasis.Consent => 0,
            GuestContactLegalBasis.SoftOptIn => 1,
            _ => 3,
        };
    }

    private static string StateOf(GuestContact? contact)
    {
        if (contact is null)
            return GuestMarketingStates.None;

        if (contact.IsSuppressed)
        {
            return CrmContactRules.IsDeliveryFailure(contact.SuppressedSource)
                ? GuestMarketingStates.Undeliverable
                : GuestMarketingStates.Withdrawn;
        }

        return contact.LegalBasis switch
        {
            GuestContactLegalBasis.Consent => CrmContactRules.NeedsConfirmation(contact)
                ? GuestMarketingStates.Pending
                : GuestMarketingStates.Confirmed,
            GuestContactLegalBasis.SoftOptIn => SoftOptInStateOf(contact),
            GuestContactLegalBasis.ServiceOnly => GuestMarketingStates.ServiceOnly,
            _ => GuestMarketingStates.None,
        };
    }

    /// <summary>
    /// A soft opt-in of a customer receives the offers and may object: the page says so. Only an address that still waits for the double
    /// opt-in (<see cref="CrmContactRules.NeedsConfirmation"/>) and was asked for it says it is waiting for the link.
    /// </summary>
    private static string SoftOptInStateOf(GuestContact contact)
    {
        if (contact.Channel != GuestContactChannel.Email)
            return GuestMarketingStates.SoftOptIn;

        if (contact.Confirmation == GuestContactConfirmation.Confirmed)
            return GuestMarketingStates.Confirmed;

        return contact.Confirmation == GuestContactConfirmation.Pending && CrmContactRules.NeedsConfirmation(contact)
            ? GuestMarketingStates.Pending
            : GuestMarketingStates.SoftOptIn;
    }

    private string ResolveAddress(Booking booking, string? typed)
    {
        var settings = crmOptions.Value;
        if (CrmNormalizer.TryNormalizeEmail(booking.Guest.Email, out var bookingAddress)
            && !OtaForwardAddress.IsForward(bookingAddress, booking.Source, settings.OtaForwardDomains))
        {
            return bookingAddress;
        }

        if (!string.IsNullOrWhiteSpace(typed)
            && CrmNormalizer.TryNormalizeEmail(typed, out var address)
            && !OtaForwardAddress.IsOnRelayDomain(address, settings.OtaForwardDomains))
        {
            return address;
        }

        throw new DomainRuleException(GuestMarketingErrorCodes.EmailInvalid, "GuestMarketingEmailInvalid");
    }

    private string ResolvePhone(Booking booking, string? typed)
    {
        var source = string.IsNullOrWhiteSpace(typed) ? booking.Guest.PhoneNumber : typed;
        return CrmNormalizer.NormalizePhone(source, crmOptions.Value.DefaultCallingCode)
            ?? throw new DomainRuleException(GuestMarketingErrorCodes.PhoneInvalid, "GuestMarketingPhoneInvalid");
    }

    private static string LanguageOf(Booking booking, string? requested)
    {
        var language = requested?.Trim().ToLowerInvariant();
        if (language is "it" or "en")
            return language;

        return string.Equals(booking.Org?.DefaultLanguage, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it";
    }

    private async Task ConsentAsync(
        Booking booking,
        GuestContactChannel channel,
        string value,
        string version,
        string? ipAddress,
        DateTime now,
        string language,
        string displayName,
        CancellationToken cancellationToken)
    {
        var channels = await ReadAsync(booking, cancellationToken);
        var hash = contactIndex.Hash(value);
        var existing = (channel == GuestContactChannel.Email ? channels.Email : channels.WhatsApp).FirstOrDefault(c => c.ValueHash == hash);

        // The same consent on the same text adds nothing, unless the address still waits for the double opt-in: given again here, the private
        // link of the booking, it needs none.
        var repeated = existing is { IsSuppressed: false, LegalBasis: GuestContactLegalBasis.Consent }
            && string.Equals(existing.BasisVersion, version, StringComparison.Ordinal)
            && !CrmContactRules.NeedsConfirmation(existing);
        if (!repeated)
        {
            // The address is the guest's by construction (ResolveAddress): no booking source makes it a relay.
            await contacts.RecordConsentAsync(
                new CrmConsentInput(
                    booking.OrgId,
                    channel,
                    value,
                    GuestContactOrigin.GuestPage,
                    version,
                    GuestConsentSource.GuestPage,
                    ipAddress,
                    now,
                    language,
                    displayName,
                    booking.Guest.GuestCrmProfileId,
                    booking.Guest.Id),
                cancellationToken);
        }
    }

    /// <summary>
    /// Withdraws the guest from a channel: every open contact of the guest on it is suppressed (the address goes on the suppression list). An
    /// e-mail address that is no contact yet is made one and suppressed, so that a notice or a booking that comes later cannot make it reachable.
    /// </summary>
    private async Task WithdrawAsync(
        Booking booking,
        GuestContactChannel channel,
        string displayName,
        string language,
        CancellationToken cancellationToken)
    {
        var channels = await ReadAsync(booking, cancellationToken);
        var open = (channel == GuestContactChannel.Email ? channels.Email : channels.WhatsApp).Where(c => !c.IsSuppressed).ToList();

        if (open.Count == 0 && channel == GuestContactChannel.Email && channels.BookingAddress is { } bookingAddress)
        {
            var made = await contacts.UpsertContactAsync(
                new CrmContactInput(
                    booking.OrgId,
                    GuestContactChannel.Email,
                    bookingAddress,
                    GuestContactOrigin.DirectBooking,
                    booking.Guest.GuestCrmProfileId,
                    booking.Guest.Id,
                    displayName,
                    language,
                    booking.Source),
                cancellationToken);
            if (made is not null && !made.IsSuppressed)
                open.Add(made);
        }

        foreach (var contact in open)
        {
            await contacts.WithdrawAsync(
                booking.OrgId,
                contact.Id,
                WithdrawalSource,
                GuestConsentSource.GuestPage,
                cancellationToken: cancellationToken);
        }
    }

    private sealed record GuestChannels(
        IReadOnlyList<GuestContact> Email,
        IReadOnlyList<GuestContact> WhatsApp,
        string? BookingAddress,
        bool BookingAddressIsReal,
        string? BookingPhone);
}
