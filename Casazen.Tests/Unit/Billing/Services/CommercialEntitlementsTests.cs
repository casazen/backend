using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CommercialEntitlementsTests
{
    private static readonly IConfiguration Config = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:OctorateConnector"] = "true",
            ["Features:MessageAssistant"] = "true",
            ["Features:FiscalDocumentIssuance"] = "true",
            ["Features:Routines"] = "true",
        }).Build();

    [Theory]
    [InlineData(CommercialCatalogs.Current, PlanTier.Starter, "")]
    [InlineData(CommercialCatalogs.Current, PlanTier.Pro, "direct-booking,compliance,operations")]
    [InlineData(CommercialCatalogs.Legacy, PlanTier.Pro, "channels,direct-booking,compliance,operations")]
    [InlineData(CommercialCatalogs.Addons2026, PlanTier.Scale, "direct-booking,compliance,ai,operations")]
    [InlineData(CommercialCatalogs.Current, PlanTier.Scale, "channels,direct-booking,compliance,ai,operations")]
    [InlineData(CommercialCatalogs.Legacy, PlanTier.Scale, "channels,direct-booking,compliance,messages-ai,operations,ai")]
    [InlineData(CommercialCatalogs.Current, PlanTier.Agency, "channels,direct-booking,compliance,operations,fiscal")]
    [InlineData(CommercialCatalogs.Legacy, PlanTier.Agency, "channels,direct-booking,compliance,operations,fiscal,sdi")]
    public void ExistingPaidWorkspaceGetsItsBaseModules(int catalog, PlanTier tier, string modules)
    {
        var org = new OrgEntity { CommercialCatalog = catalog, PlanTier = tier, SubscriptionId = "sub_legacy", SubscriptionStatus = SubscriptionStatus.Active };
        var access = CommercialEntitlements.Resolve(org, Config);
        Assert.True(access.Active);
        Assert.Equal(modules, string.Join(',', access.Modules));
    }

    [Theory]
    [InlineData(PlanTier.Starter, "[\"sdi\"]", false, false)]
    [InlineData(PlanTier.Starter, "[\"fiscal\",\"operations\"]", true, false)]
    [InlineData(PlanTier.Starter, "[\"fiscal\",\"sdi\"]", true, true)]
    [InlineData(PlanTier.Agency, "[]", true, false)]
    [InlineData(PlanTier.Agency, "[\"sdi\"]", true, true)]
    public void FiscalAndSdiFollowTheConfirmedPlanAndItsAppliedItems(PlanTier tier, string items, bool fiscal, bool sdi)
    {
        var org = new OrgEntity
        {
            PlanTier = tier,
            CommercialPaymentConfirmed = true,
            SubscriptionId = "sub_host",
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialPaidAddonsJson = items,
        };
        var access = CommercialEntitlements.Resolve(org, Config);
        Assert.Equal(fiscal, access.Modules.Contains(CommercialAddon.Fiscal));
        Assert.Equal(sdi, access.Modules.Contains(CommercialAddon.Sdi));
        Assert.Equal(tier == PlanTier.Agency, access.Modules.Contains("operations"));
    }

    [Theory]
    [InlineData(SubscriptionStatus.None, 0, false)]
    [InlineData(SubscriptionStatus.Canceled, 0, false)]
    [InlineData(SubscriptionStatus.Incomplete, 0, false)]
    [InlineData(SubscriptionStatus.Unpaid, 0, false)]
    [InlineData(SubscriptionStatus.PastDue, 8, false)]
    [InlineData(SubscriptionStatus.PastDue, 3, true)]
    [InlineData(SubscriptionStatus.Active, 0, true)]
    [InlineData(SubscriptionStatus.Trialing, 0, true)]
    public void ConfirmationAndGoodStandingControlAllModules(SubscriptionStatus status, int daysDue, bool expected)
    {
        var org = new OrgEntity
        {
            PlanTier = PlanTier.Pro,
            SubscriptionId = "sub",
            SubscriptionStatus = status,
            PastDueSince = DateTime.UtcNow.AddDays(-daysDue),
            CommercialSignupJson = new CommercialSignup { PlanTier = "Pro", Addons = ["ai"] }.Serialize(),
            CommercialPaidAddonsJson = """["ai"]""",
        };
        Assert.False(CommercialEntitlements.Resolve(org, Config).Active);
        org.CommercialPaymentConfirmed = true;
        var access = CommercialEntitlements.Resolve(org, Config);
        Assert.Equal(expected, access.Active);
        Assert.Equal(expected, access.Modules.Contains("ai"));
        Assert.Equal(expected, access.Modules.Contains("operations"));
    }

    [Theory]
    [InlineData(PlanTier.Agency, true, true, true)]
    [InlineData(PlanTier.Agency, false, true, false)]
    [InlineData(PlanTier.Agency, true, false, false)]
    [InlineData(PlanTier.Starter, true, true, false)]
    public void Resolve_AgencyBase_IncludesTheCrmOnlyWithTheFlag(PlanTier tier, bool agencyBaseCrm, bool crmMarketing, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:AgencyBaseCrm"] = agencyBaseCrm.ToString(),
            ["Features:CrmMarketing"] = crmMarketing.ToString(),
        }).Build();
        var org = new OrgEntity { CommercialCatalog = CommercialCatalogs.Base31, PlanTier = tier, CommercialPaymentConfirmed = true, CommercialRoomAllowance = 1, IsActive = true, OrgType = OrgType.Host, SubscriptionId = "sub_base", SubscriptionStatus = SubscriptionStatus.Active };

        var access = CommercialEntitlements.Resolve(org, config);

        Assert.True(access.Active);
        Assert.Equal(expected, access.Modules.Contains("crm"));
    }

    [Theory]
    [InlineData(PlanTier.Starter, "[]")]
    [InlineData(PlanTier.Starter, """["revenue"]""")]
    [InlineData(PlanTier.Agency, "[]")]
    [InlineData(PlanTier.Agency, """["revenue"]""")]
    public void Resolve_BasePlans_IncludeThePricesAndNotTheReports(PlanTier tier, string paid)
    {
        var access = CommercialEntitlements.Resolve(Paying(CommercialCatalogs.Base31, tier, paid), Config);

        Assert.Single(access.Modules, CommercialAddon.Pricing);
        Assert.DoesNotContain("revenue", access.Modules);
    }

    [Theory]
    [InlineData(CommercialCatalogs.Legacy, PlanTier.Pro, """["revenue"]""", true)]
    [InlineData(CommercialCatalogs.Addons2026, PlanTier.Pro, """["revenue"]""", true)]
    [InlineData(CommercialCatalogs.Current, PlanTier.Scale, """["revenue"]""", true)]
    [InlineData(CommercialCatalogs.Current, PlanTier.Agency, """["revenue"]""", true)]
    [InlineData(CommercialCatalogs.Legacy, PlanTier.Pro, "[]", false)]
    [InlineData(CommercialCatalogs.Addons2026, PlanTier.Scale, "[]", false)]
    [InlineData(CommercialCatalogs.Current, PlanTier.Agency, "[]", false)]
    [InlineData(CommercialCatalogs.Current, PlanTier.Starter, "[]", false)]
    [InlineData(CommercialCatalogs.Current, PlanTier.Pro, """["pricing"]""", false)]
    public void Resolve_EarlierOffers_KeepThePricesTogetherWithRevenue(int catalog, PlanTier tier, string paid, bool expected)
    {
        var access = CommercialEntitlements.Resolve(Paying(catalog, tier, paid), Config);

        Assert.True(access.Active);
        Assert.Equal(expected, access.Modules.Contains("revenue"));
        Assert.Equal(expected, access.Modules.Contains(CommercialAddon.Pricing));
    }

    [Theory]
    [InlineData(CommercialCatalogs.Base31, PlanTier.Starter, SubscriptionStatus.None)]
    [InlineData(CommercialCatalogs.Base31, PlanTier.Agency, SubscriptionStatus.Canceled)]
    [InlineData(CommercialCatalogs.Base31, PlanTier.Agency, SubscriptionStatus.Unpaid)]
    [InlineData(CommercialCatalogs.Current, PlanTier.Pro, SubscriptionStatus.Canceled)]
    public void Resolve_WithoutAnActiveSubscription_GivesNoPrices(int catalog, PlanTier tier, SubscriptionStatus status)
    {
        var org = Paying(catalog, tier, """["revenue"]""");
        org.SubscriptionStatus = status;

        var access = CommercialEntitlements.Resolve(org, Config);

        Assert.False(access.Active);
        Assert.Empty(access.Modules);
    }

    [Fact]
    public void Resolve_BasePlanNotYetPaid_GivesNoPrices()
    {
        var org = Paying(CommercialCatalogs.Base31, PlanTier.Starter, "[]");
        org.CommercialPaymentConfirmed = false;

        Assert.Empty(CommercialEntitlements.Resolve(org, Config).Modules);
    }

    [Theory]
    [InlineData(CommercialCatalogs.Legacy)]
    [InlineData(CommercialCatalogs.Addons2026)]
    [InlineData(CommercialCatalogs.Current)]
    [InlineData(CommercialCatalogs.Base31)]
    public void Pricing_IsNeverSoldNorMetered(int catalog)
    {
        Assert.DoesNotContain(CommercialAddon.For(catalog), addon => addon.Code == CommercialAddon.Pricing);
        Assert.NotNull(new CommercialSignup { Catalog = catalog, PlanTier = "Pro", Addons = [CommercialAddon.Pricing] }.Validate(catalog));
        Assert.NotNull(new CommercialSignup { Catalog = catalog, Addons = [CommercialAddon.Pricing] }.Validate(catalog));
        Assert.DoesNotContain(CommercialAddon.Pricing, AgencyUsagePricing.IncludedFor(catalog));
    }

    private static OrgEntity Paying(int catalog, PlanTier tier, string paid) => new()
    {
        CommercialCatalog = catalog,
        PlanTier = tier,
        CommercialPaymentConfirmed = true,
        CommercialRoomAllowance = 1,
        CommercialPaidAddonsJson = paid,
        SubscriptionId = "sub_prices",
        SubscriptionStatus = SubscriptionStatus.Active,
    };
}
