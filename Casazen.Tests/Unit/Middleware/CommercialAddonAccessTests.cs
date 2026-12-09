using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Web.Middleware;
using Xunit;

namespace Casazen.Tests.Unit.Middleware;

public class CommercialAddonAccessTests
{
    private static OrgEntity Paid(string paidJson, int catalog = CommercialCatalogs.Addons2026) => new()
    {
        Slug = "access",
        Name = "Access",
        CommercialSignupJson = new CommercialSignup { PlanTier = "Pro" }.Serialize(),
        CommercialPaymentConfirmed = true,
        CommercialPaidAddonsJson = paidJson,
        CommercialCatalog = catalog,
        SubscriptionStatus = SubscriptionStatus.Active,
    };

    [Theory]
    [InlineData("Routines")]
    [InlineData("AssistantDrafts")]
    [InlineData("AssistantRules")]
    public void AiFeatures_AreOneModule(string controller) =>
        Assert.Equal(CommercialAddon.Ai, CommercialAccessMiddleware.ModuleForController(controller));

    [Theory]
    [InlineData("""["ai"]""", CommercialCatalogs.Addons2026, CommercialAccessDecision.Allowed)]
    [InlineData("""["messages-ai"]""", CommercialCatalogs.Legacy, CommercialAccessDecision.Allowed)]
    [InlineData("""["crm"]""", CommercialCatalogs.Addons2026, CommercialAccessDecision.ModuleRequired)]
    public void AiModule_AcceptsTheMergedAndTheLegacyAddons(string paid, int catalog, CommercialAccessDecision expected) =>
        Assert.Equal(expected, CommercialAccessRules.Evaluate(Paid(paid, catalog), CommercialAddon.Ai));

    [Theory]
    [InlineData("""["fiscal"]""", CommercialCatalogs.Addons2026, CommercialAccessDecision.ModuleRequired)]
    [InlineData("""["fiscal","sdi"]""", CommercialCatalogs.Addons2026, CommercialAccessDecision.Allowed)]
    [InlineData("""["fiscal"]""", CommercialCatalogs.Legacy, CommercialAccessDecision.Allowed)]
    public void SdiModule_NeedsTheSdiAddon_ExceptOnTheLegacyOffer(string paid, int catalog, CommercialAccessDecision expected) =>
        Assert.Equal(expected, CommercialAccessRules.Evaluate(Paid(paid, catalog), CommercialAddon.Sdi));

    [Fact]
    public void ChannelManager_IsNotGrantedByThePlanAlone() =>
        Assert.Equal(CommercialAccessDecision.ModuleRequired, CommercialAccessRules.Evaluate(Paid("""["direct-booking"]"""), "channels"));
}
