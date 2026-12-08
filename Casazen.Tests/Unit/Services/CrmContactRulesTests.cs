using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// The answers of the consent rules for every kind of e-mail address the CRM keeps. A campaign reaches only an address the person confirmed,
/// whatever the basis (a consent, a soft opt-in of a direct booking, a line of an imported list); the host may ask the confirmation for every
/// such address not confirmed yet and not withdrawn; a consent typed on an anonymous page never replaces a basis already worth more than service
/// messages. The expressions that run in SQL and the functions that run in memory must agree.
/// </summary>
public class CrmContactRulesTests
{
    [Theory]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, false, true, false, null)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.Consent, GuestContactConfirmation.Pending, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Confirmed, false, true, false, null)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, false, false, true, CrmContactRules.ReasonNotConfirmed)]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, false, true, false, null)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed, false, false, false, CrmContactRules.ReasonNoBasis)]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.None, GuestContactConfirmation.Unconfirmed, false, false, false, CrmContactRules.ReasonNoBasis)]
    [InlineData(GuestContactOrigin.OtaForward, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, false, false, false, CrmContactRules.ReasonOtaForward)]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, true, false, false, CrmContactRules.ReasonSuppressed)]
    [InlineData(GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, true, false, false, CrmContactRules.ReasonSuppressed)]
    public void CrmContactRules_EmailAddress_IsMarketableOnlyOnceConfirmed_Test(
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation,
        bool suppressed,
        bool marketable,
        bool canRequestConfirmation,
        string? reason)
    {
        var contact = Email(origin, basis, confirmation, suppressed);

        Assert.Equal(marketable, CrmContactRules.CanReceiveMarketing(contact));
        Assert.Equal(marketable, CrmContactRules.MarketableEmail.Compile()(contact));
        Assert.Equal(canRequestConfirmation, CrmContactRules.CanRequestConfirmation(contact));
        Assert.Equal(reason, CrmContactRules.ReachabilityReason(contact));
        Assert.Equal(CrmContactRules.NeedsConfirmation(contact), CrmContactRules.AwaitingConfirmation.Compile()(contact));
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
