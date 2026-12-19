using Casazen.Core.Services;
using Casazen.Infrastructure.Billing.Services;
using Microsoft.Extensions.Configuration;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using Xunit;

namespace Casazen.Tests.Unit.Billing.Services;

public class CurrentOfferTransitionTests
{
    private static Casazen.Core.Entities.Org NewOrg(PlanTier tier, int catalog, string? paid = null, string? signup = null) => new()
    {
        Slug = "org",
        Name = "Agenzia di prova",
        PlanTier = tier,
        CommercialCatalog = catalog,
        CommercialPaidAddonsJson = paid,
        CommercialSignupJson = signup,
    };

    [Fact]
    public void Signup_Agency_PaysPerActiveApartmentWithTheModulesItKeeps()
    {
        var signup = CurrentOfferTransition.Signup(NewOrg(PlanTier.Agency, CommercialCatalogs.Addons2026), 4, keepsAi: true, keepsSdi: true);

        Assert.Null(signup.Validate(CommercialCatalogs.Base31));
        Assert.Equal(("agency", "Agency", 4, "Agenzia di prova"), (signup.Profile, signup.PlanTier, signup.Rooms, signup.AgencyName));
        Assert.Equal(new[] { CommercialAddon.Ai, CommercialAddon.Sdi }, signup.Addons);
        Assert.Equal(1, signup.VatCount);
    }

    [Theory]
    [InlineData(PlanTier.Starter)]
    [InlineData(PlanTier.Pro)]
    [InlineData(PlanTier.Scale)]
    public void Signup_HostPlans_BecomeHostWithAtLeastOneHome(PlanTier tier)
    {
        var signup = CurrentOfferTransition.Signup(NewOrg(tier, CommercialCatalogs.Legacy), 0, keepsAi: false, keepsSdi: false);

        Assert.Null(signup.Validate(CommercialCatalogs.Base31));
        Assert.Equal(("owner", "Starter", 1, null), (signup.Profile, signup.PlanTier, signup.Rooms, signup.AgencyName));
        Assert.Empty(signup.Addons);
        Assert.Equal(0, signup.VatCount);
    }

    [Fact]
    public void Signup_LongRentOwner_KeepsTheLongTermArea()
    {
        var saved = new CommercialSignup { Profile = "long-rent", PlanTier = "Starter" }.Serialize();

        var signup = CurrentOfferTransition.Signup(NewOrg(PlanTier.Pro, CommercialCatalogs.Addons2026, signup: saved), 2, false, false);

        Assert.Null(signup.Validate(CommercialCatalogs.Base31));
        Assert.Equal(("long-rent", "LongTerm", 2), (signup.Profile, signup.RentalType, signup.Rooms));
    }

    [Fact]
    public void Signup_AgencyWithThePlaceholderName_UsesTheDisplayName()
    {
        var org = NewOrg(PlanTier.Agency, CommercialCatalogs.Legacy);
        org.Name = Casazen.Core.Entities.Org.PlaceholderName;
        org.DisplayName = "Case al mare";

        Assert.Equal("Case al mare", CurrentOfferTransition.Signup(org, 12, false, false).AgencyName);
    }

    [Theory]
    [InlineData(CommercialCatalogs.Legacy, """["messages-ai"]""", CommercialAddon.Ai, true)]
    [InlineData(CommercialCatalogs.Legacy, """["ai-agents"]""", CommercialAddon.Ai, true)]
    [InlineData(CommercialCatalogs.Legacy, """["fiscal"]""", CommercialAddon.Sdi, true)]
    [InlineData(CommercialCatalogs.Addons2026, """["fiscal"]""", CommercialAddon.Sdi, false)]
    [InlineData(CommercialCatalogs.Addons2026, """["revenue","crm"]""", CommercialAddon.Ai, false)]
    [InlineData(CommercialCatalogs.Addons2026, """["sdi"]""", CommercialAddon.Sdi, true)]
    public void KeepsModule_FollowsWhatTheEarlierOfferOpens(int catalog, string paid, string module, bool kept)
    {
        var org = NewOrg(PlanTier.Pro, catalog, paid);

        Assert.Equal(kept, CurrentOfferTransition.KeepsModule(org, module,
            Casazen.Infrastructure.Services.CommercialEntitlements.ReadPaidModules(paid)));
    }

    [Fact]
    public void KeepsModule_AiIncludedInScale_IsKeptWithoutPayingForIt()
    {
        var org = NewOrg(PlanTier.Scale, CommercialCatalogs.Addons2026, "[]");

        Assert.True(CurrentOfferTransition.KeepsModule(org, CommercialAddon.Ai, []));
    }

    [Fact]
    public void IsDesignPartner_ReadsTheConfiguredWorkspaces()
    {
        var partner = NewOrg(PlanTier.Agency, CommercialCatalogs.Addons2026);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Billing:Base31:DesignPartner:OrgIds:0"] = partner.Id.ToString(),
            ["Billing:Base31:DesignPartner:OrgIds:1"] = "not-a-guid",
        }).Build();

        Assert.True(CurrentOfferTransition.IsDesignPartner(partner, config));
        Assert.False(CurrentOfferTransition.IsDesignPartner(NewOrg(PlanTier.Agency, CommercialCatalogs.Addons2026), config));
    }

    [Theory]
    [InlineData(30, "repeating", 36L, true, true)]
    [InlineData(20, "repeating", 36L, true, false)]
    [InlineData(30, "forever", null, true, false)]
    [InlineData(30, "repeating", 12L, true, false)]
    [InlineData(30, "repeating", 36L, false, false)]
    public void IsDesignPartnerCoupon_RequiresThirtyPercentForThirtySixMonths(int percent, string duration, long? months, bool valid, bool expected)
    {
        var coupon = new Stripe.Coupon
        {
            Id = CurrentOfferTransition.DesignPartnerCoupon,
            PercentOff = percent,
            Duration = duration,
            DurationInMonths = months,
            Valid = valid,
        };

        Assert.Equal(expected, CurrentOfferTransition.IsDesignPartnerCoupon(coupon));
    }
}
