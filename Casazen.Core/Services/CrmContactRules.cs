using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

/// <summary>
/// Who may be written to, on which channel and why: the only place of these rules. The contact service
/// stores the facts and asks these functions what they allow; the segments, the audiences, the campaigns and the CRM screens ask them too, so
/// there is one answer. Pure: no clock, no database.
/// </summary>
/// <remarks>
/// The legal bases are ordered by strength, <see cref="GuestContactLegalBasis.None"/> &lt; <see cref="GuestContactLegalBasis.ServiceOnly"/> &lt;
/// <see cref="GuestContactLegalBasis.SoftOptIn"/> &lt; <see cref="GuestContactLegalBasis.Consent"/> (the numbers of the enum): a weaker basis
/// never overwrites a stronger one (<see cref="Stronger"/>). A suppression is never cleared by anything here.
/// </remarks>
public static class CrmContactRules
{
    public const string ReasonSuppressed = "suppressed";

    /// <summary>
    /// The address is suppressed because mail to it no longer arrives (a permanent bounce, a spam report, the provider's own suppression),
    /// not because the guest opted out: the host must not be told the guest refused the e-mails.
    /// </summary>
    public const string ReasonUndeliverable = "undeliverable";

    public const string ReasonOtaForward = "ota_forward";

    public const string ReasonNotConfirmed = "not_confirmed";

    public const string ReasonNoBasis = "no_basis";

    public const string ReasonChannelNotAvailable = "channel_not_available";

    public const string ReasonReachable = "reachable";

    /// <summary>The person may receive the campaigns but already got the monthly limit of e-mails: the next month counts again.</summary>
    public const string ReasonCapped = "capped";

    /// <summary>
    /// An address on a domain that never receives mail (<c>example.com</c> and the other reserved ones): test or demo data, whatever its basis.
    /// </summary>
    public const string ReasonTestAddress = "test_address";

    public const string ReasonNoEmail = "no_email";

    /// <summary>
    /// The reasons of an audience, best first: a person is counted once, under the best reason among the e-mail addresses the caller sees. The
    /// first two are the ones a send reaches (now, or the next month).
    /// </summary>
    public static readonly IReadOnlyList<string> AudienceReasons =
    [
        ReasonReachable,
        ReasonCapped,
        ReasonNotConfirmed,
        ReasonNoBasis,
        ReasonOtaForward,
        ReasonTestAddress,
        ReasonUndeliverable,
        ReasonSuppressed,
        ReasonNoEmail,
    ];

    /// <summary>
    /// The audience reason of one e-mail contact, the same answer as <see cref="ReachabilityReason"/> plus two facts that need the address
    /// itself: a reserved domain (<paramref name="neverDelivered"/>, which wins, because nothing ever arrives there) and an entry of the
    /// suppression list of the org (<paramref name="onSuppressionList"/>), which is an opt-out. The monthly limit is the caller's business.
    /// </summary>
    public static string AudienceReasonOf(GuestContact contact, bool neverDelivered, bool onSuppressionList)
    {
        ArgumentNullException.ThrowIfNull(contact);

        if (neverDelivered)
            return ReasonTestAddress;
        if (onSuppressionList && !contact.IsSuppressed)
            return ReasonSuppressed;
        return ReachabilityReason(contact) ?? ReasonReachable;
    }

    public static string BestAudienceReason(IEnumerable<string> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);

        var best = ReasonNoEmail;
        var rank = AudienceReasons.Count - 1;
        foreach (var reason in reasons)
        {
            var position = AudienceRank(reason);
            if (position < rank)
            {
                best = reason;
                rank = position;
            }
        }

        return best;
    }

    private static int AudienceRank(string reason)
    {
        for (var i = 0; i < AudienceReasons.Count; i++)
        {
            if (AudienceReasons[i] == reason)
                return i;
        }

        return AudienceReasons.Count;
    }

    /// <summary>
    /// <c>SuppressedSource</c> of a contact flagged because the address was already on the suppression list when the contact was made or read
    /// again: the list does not say how the person opted out to the code that reads it, only that they did.
    /// </summary>
    public const string SuppressionSourceList = "suppression_list";

    public const string SuppressionSourceBounce = "bounce";

    public const string SuppressionSourceComplaint = "complaint";

    public const string SuppressionSourceProvider = "provider";

    /// <summary>The guest who booked ticked «I don't want to receive offers and news» at the check-in: an objection to the soft opt-in.</summary>
    public const string SuppressionSourceCheckIn = "checkin";

    public static bool IsDeliveryFailure(string? suppressedSource) =>
        suppressedSource is SuppressionSourceBounce or SuppressionSourceComplaint or SuppressionSourceProvider;

    /// <summary>
    /// The basis a contact has by where it came from. The origin decides, the caller only reports what it saw:
    /// <list type="bullet">
    /// <item><see cref="GuestContactOrigin.OtaForward"/> and <see cref="GuestContactOrigin.Manual"/>: service only.</item>
    /// <item><see cref="GuestContactOrigin.DirectBooking"/>: soft opt-in when the soft opt-in notice was recorded for the guest
    /// (<paramref name="noticeShown"/>) and the booking is a purchase (<paramref name="purchaseConfirmed"/>), else service only.</item>
    /// <item><see cref="GuestContactOrigin.OctorateContactInfo"/>: service only, and soft opt-in in the same case as a direct booking (the customer of
    /// the booking engine of the agency, only while <c>Crm:BookingEngineSoftOptIn</c> is on, which the contact service checks).</item>
    /// <item><see cref="GuestContactOrigin.CheckIn"/>: soft opt-in for the guest who booked, when the check-in recorded the soft opt-in notice
    /// (<paramref name="noticeShown"/>) and the booking is a purchase (<paramref name="purchaseConfirmed"/>); the caller does not report the
    /// notice of a guest who objected. Otherwise service only, and a consent only through <c>RecordConsentAsync</c>.</item>
    /// <item><see cref="GuestContactOrigin.GuestPage"/>: service only; a consent only through <c>RecordConsentAsync</c>.</item>
    /// <item><see cref="GuestContactOrigin.WelcomePage"/>: none, a person who left an address with no consent has given no basis; a consent only
    /// through <c>RecordConsentAsync</c>.</item>
    /// </list>
    /// Soft opt-in is for e-mail (art. 130 c. 4 Codice privacy): on another channel it is service only.
    /// </summary>
    public static GuestContactLegalBasis ResolveBasis(
        GuestContactOrigin origin,
        bool noticeShown,
        bool purchaseConfirmed,
        GuestContactChannel channel = GuestContactChannel.Email)
    {
        var basis = origin switch
        {
            GuestContactOrigin.OtaForward => GuestContactLegalBasis.ServiceOnly,
            GuestContactOrigin.Manual => GuestContactLegalBasis.ServiceOnly,
            GuestContactOrigin.OctorateContactInfo or GuestContactOrigin.DirectBooking or GuestContactOrigin.CheckIn =>
                noticeShown && purchaseConfirmed ? GuestContactLegalBasis.SoftOptIn : GuestContactLegalBasis.ServiceOnly,
            GuestContactOrigin.GuestPage => GuestContactLegalBasis.ServiceOnly,
            _ => GuestContactLegalBasis.None,
        };

        return basis == GuestContactLegalBasis.SoftOptIn && channel != GuestContactChannel.Email
            ? GuestContactLegalBasis.ServiceOnly
            : basis;
    }

    public static GuestContactLegalBasis Stronger(GuestContactLegalBasis first, GuestContactLegalBasis second) =>
        first >= second ? first : second;

    public static bool IsPurchase(BookingStatus status) =>
        status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut;

    /// <summary>
    /// The origin of a contact built from the guest record of a booking: an e-mail address that is an OTA forward (<paramref name="isForward"/>,
    /// see <c>OtaForwardAddress</c>) is <see cref="GuestContactOrigin.OtaForward"/>; otherwise a direct booking is
    /// <see cref="GuestContactOrigin.DirectBooking"/> and anything else (entered by the host, a block of a calendar, a guest with no booking) is
    /// <see cref="GuestContactOrigin.Manual"/>. Only an e-mail address is a forward: the phone number of an OTA guest is a number like another.
    /// </summary>
    public static GuestContactOrigin OriginOfBooking(BookingSource? source, bool isForward, GuestContactChannel channel)
    {
        if (channel == GuestContactChannel.Email && isForward)
            return GuestContactOrigin.OtaForward;

        return source == BookingSource.Direct ? GuestContactOrigin.DirectBooking : GuestContactOrigin.Manual;
    }

    /// <summary>
    /// An e-mail address that may receive promotions: a soft opt-in or a consent, not suppressed, not an OTA relay. An address the guest gave
    /// while buying or staying needs nothing more: its basis was recorded by the checkout, the check-in or the guest page (the private link of
    /// the booking), or it is the soft opt-in of a contact one of them or the booking engine made, which rests on the notice of the purchase.
    /// An address from an anonymous source (an imported list, the welcome page) needs the double opt-in
    /// (<see cref="GuestContactConfirmation.Confirmed"/>): nothing else proves that its owner asked. So does a consent with no recorded source
    /// (the old yes/no flag of the guest), because nothing shows where it was given.
    /// </summary>
    public static readonly Expression<Func<GuestContact, bool>> MarketableEmail = contact =>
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
                && contact.ConsentSource != GuestConsentSource.HistoricalImport));

    /// <summary>
    /// An e-mail address whose basis allows promotions once the person confirms it: the double opt-in may be asked for it, and only for it (an
    /// address given while buying or staying never needs it, see <see cref="MarketableEmail"/>). A suppression is checked apart
    /// (<see cref="CanRequestConfirmation"/>), so that the refusal says why.
    /// </summary>
    public static readonly Expression<Func<GuestContact, bool>> AwaitingConfirmation = contact =>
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
            || contact.ConsentSource == GuestConsentSource.HistoricalImport);

    /// <summary>
    /// A contact that came from a list the host imported. The origin never changes after the import; the consent source is kept too, for the
    /// addresses of a list that were stored as OTA forwards. A later consent replaces the source, never the origin.
    /// </summary>
    public static readonly Expression<Func<GuestContact, bool>> IsImport = contact =>
        contact.Origin == GuestContactOrigin.Imported || contact.ConsentSource == GuestConsentSource.HistoricalImport;

    /// <summary>
    /// A contact that came without a booking: a list the host imported or the welcome page of a property. Origin is fixed when the contact is made;
    /// the consent source covers the addresses of a list that were stored as OTA forwards.
    /// </summary>
    public static readonly Expression<Func<GuestContact, bool>> IsLeadContact = contact =>
        contact.Origin == GuestContactOrigin.Imported
        || contact.Origin == GuestContactOrigin.WelcomePage
        || contact.ConsentSource == GuestConsentSource.HistoricalImport
        || contact.ConsentSource == GuestConsentSource.WelcomePage;

    private static readonly Func<GuestContact, bool> IsLeadContactCheck = IsLeadContact.Compile();

    private static readonly Func<GuestContact, bool> MarketableEmailCheck = MarketableEmail.Compile();

    private static readonly Func<GuestContact, bool> AwaitingConfirmationCheck = AwaitingConfirmation.Compile();

    private static readonly Func<GuestContact, bool> IsImportCheck = IsImport.Compile();

    public static bool CanReceiveMarketing(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        if (contact.IsSuppressed)
            return false;

        return contact.Channel == GuestContactChannel.Email
            ? MarketableEmailCheck(contact)
            : contact.LegalBasis == GuestContactLegalBasis.Consent;
    }

    public static bool NeedsConfirmation(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        return AwaitingConfirmationCheck(contact);
    }

    public static bool CanRequestConfirmation(GuestContact contact) => NeedsConfirmation(contact) && !contact.IsSuppressed;

    public static bool IsLead(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        return IsLeadContactCheck(contact);
    }

    public static bool IsImported(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        return IsImportCheck(contact);
    }

    /// <summary>
    /// Whether a consent typed on an anonymous page (the welcome page of a property, reached with the printed code) may be put on the contact:
    /// such a form proves nothing about who owns the address, so it may add a consent where there is no basis worth more than the service
    /// messages, but never replace or reset one (a soft opt-in, a consent, a confirmation or the evidence they rest on).
    /// </summary>
    public static bool AnonymousConsentMayApply(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        return contact.LegalBasis < GuestContactLegalBasis.SoftOptIn
            && contact.Confirmation == GuestContactConfirmation.Unconfirmed
            && contact.ConfirmedAt is null;
    }

    public static bool CanReceiveService(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        return contact.LegalBasis != GuestContactLegalBasis.None;
    }

    public static bool HasProvider(GuestContactChannel channel) => channel == GuestContactChannel.Email;

    public static string? ReachabilityReason(GuestContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);

        if (contact.IsSuppressed)
            return IsDeliveryFailure(contact.SuppressedSource) ? ReasonUndeliverable : ReasonSuppressed;

        if (contact.Channel == GuestContactChannel.Email && contact.Origin == GuestContactOrigin.OtaForward)
            return ReasonOtaForward;

        if (!CanReceiveMarketing(contact))
            return NeedsConfirmation(contact) ? ReasonNotConfirmed : ReasonNoBasis;

        return HasProvider(contact.Channel) ? null : ReasonChannelNotAvailable;
    }
}
