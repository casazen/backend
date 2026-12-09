using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// The answers of the consent rules for every kind of e-mail address the CRM keeps. An address the guest gave while buying or staying (the
/// checkout, the check-in, the guest page, the booking engine) reaches the campaigns on its basis, with no confirmation; an address from an
/// anonymous source (an imported list, the welcome page) only once the person confirmed it, and only for such an address may the host ask the
/// confirmation. So does a consent with no recorded source (the old yes/no flag of a guest): nothing shows where it was given. A suppression
/// always wins; a consent typed on an anonymous page never replaces a basis already worth more than service messages.
/// The expressions that run in SQL and the functions that run in memory must agree.
/// </summary>
public class CrmContactRulesTests
{
    [Theory]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.GuestPortal, false, true, false, null)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPortal, false, true, false, null)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPortal, false, true, false, null)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.BookingCheckout, false, true, false, null)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Pending, null, false, true, false, null)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Confirmed, GuestConsentSource.BookingCheckout, false, true, false, null)]
    [InlineData(GuestContactOrigin.OctorateContactInfo, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.BookingCheckout, false, true, false, null)]
    [InlineData(GuestContactOrigin.GuestPage, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPage, false, true, false, null)]
    [InlineData(GuestContactOrigin.Manual, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPage, false, true, false, null)]
    [InlineData(GuestContactOrigin.Manual, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPortal, false, true, false, null)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPortal, false, true, false, null)]
    [InlineData(GuestContactOrigin.Manual, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, null, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, null, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, null, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.Consent, GuestContactConfirmation.Pending, GuestConsentSource.WelcomePage, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.WelcomePage, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.HistoricalImport, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.HistoricalImport, false, true, false, null)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed, null, false, false, false, CrmContactRules.ReasonNoBasis)]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.None, GuestContactConfirmation.Unconfirmed, null, false, false, false, CrmContactRules.ReasonNoBasis)]
    [InlineData(GuestContactOrigin.OtaForward, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.GuestPortal, false, false, false, CrmContactRules.ReasonOtaForward)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.GuestPortal, true, false, false, CrmContactRules.ReasonSuppressed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.BookingCheckout, true, false, false, CrmContactRules.ReasonSuppressed)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.HistoricalImport, true, false, false, CrmContactRules.ReasonSuppressed)]
    public void CrmContactRules_EmailAddress_GivenForAStayNeedsNoConfirmation_AnAnonymousOneDoes_Test(
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation,
        GuestConsentSource? source,
        bool suppressed,
        bool marketable,
        bool canRequestConfirmation,
        string? reason)
    {
        var contact = Email(origin, basis, confirmation, suppressed);
        contact.ConsentSource = source;

        Assert.Equal(marketable, CrmReachability.StayTied.CanReceiveMarketing(contact));
        Assert.Equal(marketable, CrmReachability.StayTied.MarketableEmail.Compile()(contact));
        Assert.Equal(canRequestConfirmation, CrmReachability.StayTied.CanRequestConfirmation(contact));
        Assert.Equal(reason, CrmReachability.StayTied.ReachabilityReason(contact));
        Assert.Equal(CrmReachability.StayTied.NeedsConfirmation(contact), CrmReachability.StayTied.AwaitingConfirmation.Compile()(contact));
        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(contact) && CrmReachability.StayTied.NeedsConfirmation(contact));
    }

    [Fact]
    public void CrmContactRules_ObjectionAtTheCheckIn_IsASuppressionTheHostSeesAsAnOptOut_Test()
    {
        var objected = Email(GuestContactOrigin.CheckIn, GuestContactLegalBasis.ServiceOnly, suppressed: true);
        objected.ConsentSource = GuestConsentSource.GuestPortal;
        objected.SuppressedSource = CrmContactRules.SuppressionSourceCheckIn;

        Assert.False(CrmReachability.StayTied.CanReceiveMarketing(objected));
        Assert.False(CrmReachability.StayTied.CanRequestConfirmation(objected));
        Assert.False(CrmContactRules.IsDeliveryFailure(objected.SuppressedSource));
        Assert.Equal(CrmContactRules.ReasonSuppressed, CrmReachability.StayTied.ReachabilityReason(objected));

        objected.LegalBasis = GuestContactLegalBasis.SoftOptIn;
        Assert.False(CrmReachability.StayTied.MarketableEmail.Compile()(objected));
    }

    [Theory]
    [InlineData(GuestContactOrigin.CheckIn, true, true, GuestContactLegalBasis.SoftOptIn)]
    [InlineData(GuestContactOrigin.CheckIn, false, true, GuestContactLegalBasis.ServiceOnly)]
    [InlineData(GuestContactOrigin.CheckIn, true, false, GuestContactLegalBasis.ServiceOnly)]
    [InlineData(GuestContactOrigin.DirectBooking, true, true, GuestContactLegalBasis.SoftOptIn)]
    [InlineData(GuestContactOrigin.OctorateContactInfo, true, true, GuestContactLegalBasis.SoftOptIn)]
    [InlineData(GuestContactOrigin.GuestPage, true, true, GuestContactLegalBasis.ServiceOnly)]
    [InlineData(GuestContactOrigin.Manual, true, true, GuestContactLegalBasis.ServiceOnly)]
    [InlineData(GuestContactOrigin.OtaForward, true, true, GuestContactLegalBasis.ServiceOnly)]
    [InlineData(GuestContactOrigin.WelcomePage, true, true, GuestContactLegalBasis.None)]
    [InlineData(GuestContactOrigin.Imported, true, true, GuestContactLegalBasis.None)]
    public void CrmContactRules_ResolveBasis_SoftOptInOnlyForThePurchaserWhoSawTheNotice_Test(
        GuestContactOrigin origin, bool noticeShown, bool purchase, GuestContactLegalBasis expected)
    {
        Assert.Equal(expected, CrmContactRules.ResolveBasis(origin, noticeShown, purchase));
    }

    [Fact]
    public void CrmContactRules_ResolveBasis_CheckInSoftOptInIsForTheEmailOnly_Test()
    {
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, CrmContactRules.ResolveBasis(GuestContactOrigin.CheckIn, true, true, GuestContactChannel.Phone));
        Assert.Equal(GuestContactLegalBasis.ServiceOnly, CrmContactRules.ResolveBasis(GuestContactOrigin.CheckIn, true, true, GuestContactChannel.WhatsApp));
    }

    [Theory]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.GuestPortal, false, true, false, null)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPortal, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPortal, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.BookingCheckout, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Confirmed, GuestConsentSource.BookingCheckout, false, true, false, null)]
    [InlineData(GuestContactOrigin.OctorateContactInfo, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.BookingCheckout, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.GuestPage, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestConsentSource.GuestPage, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.Consent, GuestContactConfirmation.Pending, GuestConsentSource.WelcomePage, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.HistoricalImport, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.HistoricalImport, false, true, false, null)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed, null, false, false, false, CrmContactRules.ReasonNoBasis)]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.None, GuestContactConfirmation.Unconfirmed, null, false, false, false, CrmContactRules.ReasonNoBasis)]
    [InlineData(GuestContactOrigin.OtaForward, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.GuestPortal, false, false, false, CrmContactRules.ReasonOtaForward)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, GuestConsentSource.GuestPortal, true, false, false, CrmContactRules.ReasonSuppressed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, GuestConsentSource.BookingCheckout, true, false, false, CrmContactRules.ReasonSuppressed)]
    public void CrmReachability_FlagOff_EveryEmailAddressIsMarketableOnlyOnceConfirmed_Test(
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation,
        GuestConsentSource? source,
        bool suppressed,
        bool marketable,
        bool canRequestConfirmation,
        string? reason)
    {
        var off = CrmReachability.For(new TestFeatureFlags());
        var contact = Email(origin, basis, confirmation, suppressed);
        contact.ConsentSource = source;

        Assert.Same(CrmReachability.DoubleOptIn, off);
        Assert.Equal(marketable, off.CanReceiveMarketing(contact));
        Assert.Equal(marketable, off.MarketableEmail.Compile()(contact));
        Assert.Equal(canRequestConfirmation, off.CanRequestConfirmation(contact));
        Assert.Equal(reason, off.ReachabilityReason(contact));
        Assert.Equal(off.NeedsConfirmation(contact), off.AwaitingConfirmation.Compile()(contact));
    }

    [Theory]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.ServiceOnly)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn)]
    [InlineData(GuestContactOrigin.OctorateContactInfo, GuestContactLegalBasis.SoftOptIn)]
    [InlineData(GuestContactOrigin.GuestPage, GuestContactLegalBasis.ServiceOnly)]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.None)]
    public void CrmReachability_FlagOff_TheCheckInGivesNoSoftOptIn_Test(GuestContactOrigin origin, GuestContactLegalBasis expected)
    {
        Assert.Equal(expected, CrmReachability.For(new TestFeatureFlags()).ResolveBasis(origin, noticeShown: true, purchaseConfirmed: true));
    }

    [Fact]
    public void CrmReachability_For_ReadsOnlyTheCheckInSoftOptInFlag_Test()
    {
        Assert.Same(CrmReachability.DoubleOptIn, CrmReachability.For((Casazen.Core.Features.IFeatureFlags?)null));
        Assert.Same(CrmReachability.DoubleOptIn, CrmReachability.For(new TestFeatureFlags(Casazen.Core.Features.FeatureFlags.CrmMarketing)));
        Assert.Same(CrmReachability.StayTied, CrmReachability.For(new TestFeatureFlags(Casazen.Core.Features.FeatureFlags.CheckInSoftOptIn)));
        Assert.Equal(
            GuestContactLegalBasis.SoftOptIn,
            CrmReachability.StayTied.ResolveBasis(GuestContactOrigin.CheckIn, noticeShown: true, purchaseConfirmed: true));
    }

    [Fact]
    public void CrmContactRules_ImportedContact_IsKnownByItsOriginOrByItsSource_Test()
    {
        Assert.True(CrmContactRules.IsImported(Email(GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn)));

        var forwardOfAList = Email(GuestContactOrigin.OtaForward, GuestContactLegalBasis.ServiceOnly);
        forwardOfAList.ConsentSource = GuestConsentSource.HistoricalImport;
        Assert.True(CrmContactRules.IsImported(forwardOfAList));
        Assert.True(CrmContactRules.IsImport.Compile()(forwardOfAList));

        Assert.False(CrmContactRules.IsImported(Email(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn)));
    }

    [Theory]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.None, GuestContactConfirmation.Unconfirmed, false, true)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed, false, true)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, false, false)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, false, false)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Pending, false, false)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed, true, false)]
    public void CrmContactRules_AnonymousConsent_AppliesOnlyWhereNothingWorthMoreIsThere_Test(
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation,
        bool confirmedBefore,
        bool applies)
    {
        var contact = Email(origin, basis, confirmation);
        if (confirmedBefore)
            contact.ConfirmedAt = new DateTime(2026, 1, 10, 9, 0, 0, DateTimeKind.Utc);

        Assert.Equal(applies, CrmContactRules.AnonymousConsentMayApply(contact));
    }

    private static GuestContact Email(
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation = GuestContactConfirmation.Unconfirmed,
        bool suppressed = false) => new()
        {
            Channel = GuestContactChannel.Email,
            Value = "ospite@example.com",
            Origin = origin,
            LegalBasis = basis,
            Confirmation = confirmation,
            IsSuppressed = suppressed,
        };
}
