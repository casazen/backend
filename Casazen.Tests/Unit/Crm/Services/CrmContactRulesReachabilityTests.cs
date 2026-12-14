using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CrmContactRulesReachabilityTests
{
    [Theory]
    [InlineData(CrmContactRules.SuppressionSourceBounce, CrmContactRules.ReasonUndeliverable)]
    [InlineData(CrmContactRules.SuppressionSourceComplaint, CrmContactRules.ReasonUndeliverable)]
    [InlineData(CrmContactRules.SuppressionSourceProvider, CrmContactRules.ReasonUndeliverable)]
    [InlineData("unsubscribe", CrmContactRules.ReasonSuppressed)]
    [InlineData("manual", CrmContactRules.ReasonSuppressed)]
    [InlineData("gdpr", CrmContactRules.ReasonSuppressed)]
    [InlineData("suppression_list", CrmContactRules.ReasonSuppressed)]
    [InlineData(null, CrmContactRules.ReasonSuppressed)]
    public void ReachabilityReason_SuppressedContact_TellsADeliveryFailureFromAnOptOut(string? source, string expected)
    {
        var contact = new GuestContact
        {
            Channel = GuestContactChannel.Email,
            Value = "ospite@example.com",
            Origin = GuestContactOrigin.CheckIn,
            LegalBasis = GuestContactLegalBasis.Consent,
            Confirmation = GuestContactConfirmation.Confirmed,
            IsSuppressed = true,
            SuppressedSource = source,
        };

        Assert.Equal(expected, CrmReachability.DoubleOptIn.ReachabilityReason(contact));
        Assert.False(CrmReachability.DoubleOptIn.CanReceiveMarketing(contact));
    }

    [Theory]
    [InlineData("bounce", true)]
    [InlineData("complaint", true)]
    [InlineData("provider", true)]
    [InlineData("unsubscribe", false)]
    [InlineData("BOUNCE", false)]
    [InlineData(null, false)]
    public void IsDeliveryFailure_OnlyTheSourcesWrittenByTheDeliveryEvents(string? source, bool expected)
    {
        Assert.Equal(expected, CrmContactRules.IsDeliveryFailure(source));
    }
}
