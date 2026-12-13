using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Middleware;

public class CommercialAddonAccessTests
{
    private static OrgEntity Paid(string paidJson, int catalog = CommercialCatalogs.Addons2026) => new()
    {
        Slug = "access",
        PlanTier = PlanTier.Pro,
        Name = "Access",
        CommercialSignupJson = new CommercialSignup { PlanTier = "Pro" }.Serialize(),
        CommercialPaymentConfirmed = true,
        CommercialPaidAddonsJson = paidJson,
        CommercialCatalog = catalog,
        SubscriptionStatus = SubscriptionStatus.Active,
    };

    [Theory]
    [InlineData("""["ai"]""", CommercialCatalogs.Addons2026, true)]
    [InlineData("""["messages-ai"]""", CommercialCatalogs.Legacy, true)]
    [InlineData("""["crm"]""", CommercialCatalogs.Addons2026, false)]
    public void AiModule_AcceptsTheMergedAndTheLegacyAddons(string paid, int catalog, bool expected) =>
        Assert.Equal(expected, CommercialEntitlements.Resolve(Paid(paid, catalog), CommercialTestWorkspace.Configuration).Modules.Contains(CommercialAddon.Ai));

    [Theory]
    [InlineData("""["fiscal"]""", CommercialCatalogs.Addons2026, false)]
    [InlineData("""["fiscal","sdi"]""", CommercialCatalogs.Addons2026, true)]
    [InlineData("""["fiscal"]""", CommercialCatalogs.Legacy, true)]
    public void SdiModule_NeedsTheSdiAddon_ExceptOnTheLegacyOffer(string paid, int catalog, bool expected) =>
        Assert.Equal(expected, CommercialEntitlements.Resolve(Paid(paid, catalog), CommercialTestWorkspace.Configuration).Modules.Contains(CommercialAddon.Sdi));

    [Fact]
    public void ChannelManager_IsNotGrantedByThePlanAlone() =>
        Assert.False(CommercialEntitlements.Resolve(Paid("""["direct-booking"]"""), CommercialTestWorkspace.Configuration).Modules.Contains("channels"));
}
