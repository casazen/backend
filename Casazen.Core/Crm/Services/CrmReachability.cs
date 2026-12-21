using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;

namespace Casazen.Core.Services;

/// <summary>
/// Who may receive promotions, and who must confirm first: the part of <see cref="CrmContactRules"/> that the feature flag
/// <see cref="FeatureFlags.CheckInSoftOptIn"/> changes, as two fixed sets of rules. <see cref="For(IFeatureFlags?)"/> is the only place that reads
/// the flag; every service that counts, selects or describes the reachable guests asks the set it returns, so the segments, the audiences, the
/// campaigns and the CRM screens never disagree.
/// </summary>
/// <remarks>
/// <see cref="DoubleOptIn"/> (flag off): every address needs the double opt-in, a soft opt-in too, and the check-in gives no soft opt-in.
/// <see cref="StayTied"/> (flag on): an address the guest gave while buying or staying is reachable on its recorded basis, with no confirmation
/// e-mail; only an address from an anonymous source (an imported list, the welcome page) or a consent with no recorded source needs it.
/// </remarks>
public sealed class CrmReachability
{
    /// <summary>
    /// Every e-mail address needs the double opt-in (<see cref="GuestContactConfirmation.Confirmed"/>), a soft opt-in too: art. 130 c. 4 Codice
    /// privacy lets the host write about its own similar services without a consent, but nothing checks that the text of a campaign stays within
    /// them, so a campaign goes only to people who confirmed they want it.
    /// </summary>
    public static readonly CrmReachability DoubleOptIn = new(
        checkInSoftOptIn: false,
        marketableEmail: contact =>
            contact.Channel == GuestContactChannel.Email
            && !contact.IsSuppressed
            && contact.Origin != GuestContactOrigin.OtaForward
            && (contact.LegalBasis == GuestContactLegalBasis.SoftOptIn || contact.LegalBasis == GuestContactLegalBasis.Consent)
            && contact.Confirmation == GuestContactConfirmation.Confirmed,
        awaitingConfirmation: contact =>
            contact.Channel == GuestContactChannel.Email
            && contact.Origin != GuestContactOrigin.OtaForward
            && (contact.LegalBasis == GuestContactLegalBasis.SoftOptIn || contact.LegalBasis == GuestContactLegalBasis.Consent)
            && contact.Confirmation != GuestContactConfirmation.Confirmed);

    /// <summary>
    /// An address the guest gave while buying or staying needs nothing more: its basis was recorded by the checkout, the check-in or the guest
    /// page (the private link of the booking), or it is the soft opt-in of a contact one of them or the booking engine made, which rests on the
    /// notice of the purchase. An address from an anonymous source (an imported list, the welcome page) needs the double opt-in: nothing else
    /// proves that its owner asked. So does a consent with no recorded source (the old yes/no flag of the guest), because nothing shows where it
    /// was given.
    /// </summary>
    public static readonly CrmReachability StayTied = new(
        checkInSoftOptIn: true,
        marketableEmail: contact =>
            contact.Channel == GuestContactChannel.Email
            && !contact.IsSuppressed
            && contact.Origin != GuestContactOrigin.OtaForward
            && (contact.LegalBasis == GuestContactLegalBasis.SoftOptIn || contact.LegalBasis == GuestContactLegalBasis.Consent)
            && (contact.Confirmation == GuestContactConfirmation.Confirmed
                || contact.ConsentSource == GuestConsentSource.BookingCheckout
                || contact.ConsentSource == GuestConsentSource.GuestPortal
                || contact.ConsentSource == GuestConsentSource.GuestPage
                || (contact.LegalBasis == GuestContactLegalBasis.SoftOptIn
                    && (contact.Origin == GuestContactOrigin.DirectBooking
                        || contact.Origin == GuestContactOrigin.CheckIn
                        || contact.Origin == GuestContactOrigin.GuestPage
                        || contact.Origin == GuestContactOrigin.OctorateContactInfo)
                    && contact.ConsentSource != GuestConsentSource.WelcomePage
                    && contact.ConsentSource != GuestConsentSource.HistoricalImport)),
        awaitingConfirmation: contact =>
            contact.Channel == GuestContactChannel.Email
            && contact.Origin != GuestContactOrigin.OtaForward
            && (contact.LegalBasis == GuestContactLegalBasis.SoftOptIn || contact.LegalBasis == GuestContactLegalBasis.Consent)
            && contact.Confirmation != GuestContactConfirmation.Confirmed
            && contact.ConsentSource != GuestConsentSource.BookingCheckout
            && contact.ConsentSource != GuestConsentSource.GuestPortal
            && contact.ConsentSource != GuestConsentSource.GuestPage
            && (contact.LegalBasis != GuestContactLegalBasis.SoftOptIn
                || (contact.Origin != GuestContactOrigin.DirectBooking
                    && contact.Origin != GuestContactOrigin.CheckIn
                    && contact.Origin != GuestContactOrigin.GuestPage
                    && contact.Origin != GuestContactOrigin.OctorateContactInfo)
                || contact.ConsentSource == GuestConsentSource.WelcomePage
                || contact.ConsentSource == GuestConsentSource.HistoricalImport));

    private readonly Func<GuestContact, bool> _marketableEmailCheck;

    private readonly Func<GuestContact, bool> _awaitingConfirmationCheck;

    private CrmReachability(
        bool checkInSoftOptIn,
        Expression<Func<GuestContact, bool>> marketableEmail,
        Expression<Func<GuestContact, bool>> awaitingConfirmation)
    {
        CheckInSoftOptIn = checkInSoftOptIn;
        MarketableEmail = marketableEmail;
        AwaitingConfirmation = awaitingConfirmation;
        _marketableEmailCheck = marketableEmail.Compile();
        _awaitingConfirmationCheck = awaitingConfirmation.Compile();
    }

    public static CrmReachability For(bool checkInSoftOptIn) => checkInSoftOptIn ? StayTied : DoubleOptIn;

    public static CrmReachability For(IFeatureFlags? featureFlags) =>
        For(featureFlags?.IsEnabled(FeatureFlags.CheckInSoftOptIn) == true);

    /// <summary>
    /// The check-in shows the soft opt-in notice to the guest who booked and takes the objection under it, and an address given while buying or
    /// staying gets no confirmation e-mail: it is reachable as soon as its basis is recorded.
    /// </summary>
    public bool CheckInSoftOptIn { get; }

    /// <summary>An e-mail address that may receive promotions: a soft opt-in or a consent, not suppressed, not an OTA relay, and as above.</summary>
    public Expression<Func<GuestContact, bool>> MarketableEmail { get; }

    /// <summary>
    /// An e-mail address whose basis allows promotions once the person confirms it: the double opt-in may be asked for it, and only for it. A
    /// suppression is checked apart (<see cref="CanRequestConfirmation"/>), so that the refusal says why.
    /// </summary>
    public Expression<Func<GuestContact, bool>> AwaitingConfirmation { get; }

    /// <summary>
    /// The basis a contact has by where it came from (<see cref="CrmContactRules.ResolveBasis"/>). With <see cref="CheckInSoftOptIn"/> off the
    /// check-in gives no soft opt-in: a check-in contact is service only, and a consent only through <c>RecordConsentAsync</c>.
    /// </summary>
    public GuestContactLegalBasis ResolveBasis(
        GuestContactOrigin origin,
        bool noticeShown,
        bool purchaseConfirmed,
        GuestContactChannel channel = GuestContactChannel.Email) =>
        origin == GuestContactOrigin.CheckIn && !CheckInSoftOptIn
            ? GuestContactLegalBasis.ServiceOnly
            : CrmContactRules.ResolveBasis(origin, noticeShown, purchaseConfirmed, channel);

    public bool CanReceiveMarketing(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        if (contact.IsSuppressed)
            return false;

        return contact.Channel == GuestContactChannel.Email
            ? _marketableEmailCheck(contact)
            : contact.LegalBasis == GuestContactLegalBasis.Consent;
    }

    public bool NeedsConfirmation(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        return _awaitingConfirmationCheck(contact);
    }

    public bool CanRequestConfirmation(GuestContact contact) => NeedsConfirmation(contact) && !contact.IsSuppressed;

    public string? ReachabilityReason(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        if (contact.IsSuppressed)
            return CrmContactRules.IsDeliveryFailure(contact.SuppressedSource) ? CrmContactRules.ReasonUndeliverable : CrmContactRules.ReasonSuppressed;

        if (contact.Channel == GuestContactChannel.Email && contact.Origin == GuestContactOrigin.OtaForward)
            return CrmContactRules.ReasonOtaForward;

        if (!CanReceiveMarketing(contact))
            return NeedsConfirmation(contact) ? CrmContactRules.ReasonNotConfirmed : CrmContactRules.ReasonNoBasis;

        return CrmContactRules.HasProvider(contact.Channel) ? null : CrmContactRules.ReasonChannelNotAvailable;
    }

    /// <summary>
    /// The audience reason of one e-mail contact, the same answer as <see cref="ReachabilityReason"/> plus two facts that need the address
    /// itself: a reserved domain (<paramref name="neverDelivered"/>, which wins, because nothing ever arrives there) and an entry of the
    /// suppression list of the org (<paramref name="onSuppressionList"/>), which is an opt-out. The monthly limit is the caller's business.
    /// </summary>
    public string AudienceReasonOf(GuestContact contact, bool neverDelivered, bool onSuppressionList)
    {
        ArgumentNullException.ThrowIfNull(contact);

        if (neverDelivered)
            return CrmContactRules.ReasonTestAddress;
        if (onSuppressionList && !contact.IsSuppressed)
            return CrmContactRules.ReasonSuppressed;
        return ReachabilityReason(contact) ?? CrmContactRules.ReasonReachable;
    }
}
