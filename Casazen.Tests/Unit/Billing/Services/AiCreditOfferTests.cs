using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Billing.Services;

public class AiCreditOfferTests
{
    private sealed class Flags(params string[] on) : IFeatureFlags
    {
        public bool IsEnabled(string flag) => on.Contains(flag);
    }

    private static Casazen.Core.Entities.Org NewOrg(int catalog, string? paid, string? signup = null, OrgType type = OrgType.Host) => new()
    {
        Slug = "org",
        Name = "Org",
        OrgType = type,
        CommercialCatalog = catalog,
        CommercialPaidAddonsJson = paid,
        CommercialSignupJson = signup,
    };

    [Theory]
    [InlineData(CommercialCatalogs.Addons2026, """["ai"]""")]
    [InlineData(CommercialCatalogs.NativeIdentification, """["ai","sdi"]""")]
    public void EarlierOfferWithPaidAi_CountsAtTheListPriceOnlyWithTheFlag(int catalog, string paid)
    {
        var org = NewOrg(catalog, paid);

        Assert.False(AiCreditOffer.Counts(org, new Flags()));
        Assert.True(AiCreditOffer.Counts(org, new Flags(FeatureFlags.PreviousOfferAiCredit)));
        Assert.True(AiCreditOffer.ListPrice(org, new Flags(FeatureFlags.PreviousOfferAiCredit)));
    }

    [Fact]
    public void EarlierOfferWithoutAi_LegacyCatalog_SignedUpOrSupplier_KeepTheirRules()
    {
        var flags = new Flags(FeatureFlags.PreviousOfferAiCredit);

        Assert.False(AiCreditOffer.Counts(NewOrg(CommercialCatalogs.Addons2026, """["sdi"]"""), flags));
        Assert.False(AiCreditOffer.Counts(NewOrg(CommercialCatalogs.Legacy, """["messages-ai"]"""), flags));
        Assert.False(AiCreditOffer.Counts(NewOrg(CommercialCatalogs.Addons2026, """["ai"]""", type: OrgType.Supplier), flags));
        var signedUp = NewOrg(CommercialCatalogs.Addons2026, """["ai"]""", signup: "{}");
        Assert.True(AiCreditOffer.Counts(signedUp, flags));
        Assert.False(AiCreditOffer.ListPrice(signedUp, flags));
        Assert.True(AiCreditOffer.ListPrice(NewOrg(CommercialCatalogs.Base31, null), new Flags()));
    }
}
