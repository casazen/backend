using Casazen.Core.Billing.Services;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Stripe;
using Xunit;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using SubscriptionStatus = Casazen.Core.Entities.Enums.SubscriptionStatus;

namespace Casazen.Tests.Unit.Billing.Services;

public sealed class DesignPartnerTests
{
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Features:Base31Checkout"] = "true",
        ["Features:DesignPartnerProgram"] = "true",
        ["Features:AiTokenCredit"] = "true",
        ["Features:Routines"] = "true",
        ["Features:FiscalDocumentIssuance"] = "true",
        ["Features:SdiSubmission"] = "true",
        ["Features:SdiQuota31"] = "true",
        ["Sdi:Provider:Name"] = "invoicetronic",
        ["Sdi:Provider:ApiKey"] = "fake",
        ["Sdi:Provider:WebhookSecret"] = new string('s', 32),
        ["Sdi:Quota:IndexKey"] = new string('k', 32),
        ["Billing:Base31:Prices:host"] = "price_host",
        ["Billing:Base31:Prices:extra-home"] = "price_extra",
        ["Billing:Base31:Prices:agency"] = "price_agency",
        ["Billing:Base31:Prices:sdi"] = "price_sdi",
        ["Billing:Base31:Prices:ai"] = "price_ai",
        ["Billing:Base31:Prices:ai-partner"] = "price_ai_partner",
        ["Billing:Base31:Prices:sdi-partner"] = "price_sdi_partner",
    }).Build();

    private static readonly CommercialSignup Partner = new()
    {
        Catalog = CommercialCatalogs.Base31,
        Profile = "agency",
        AgencyName = "Example Partner",
        PlanTier = "Agency",
        Rooms = 3,
        Addons = [CommercialAddon.Ai, CommercialAddon.Sdi],
        VatCount = 1,
        PartnerCode = "PARTNER-TEST",
    };

    private static OrgEntity Workspace(CommercialSignup signup) => new()
    {
        CommercialCatalog = CommercialCatalogs.Base31,
        PlanTier = PlanTier.Agency,
        CommercialSignupJson = signup.Serialize(),
        SubscriptionId = "sub_partner",
        StripeCustomerId = "cus_partner",
        CommercialPaymentConfirmed = true,
        SubscriptionStatus = SubscriptionStatus.Active,
    };

    private static Subscription Live(OrgEntity org, CommercialSignup signup) => new()
    {
        Id = org.SubscriptionId,
        CustomerId = org.StripeCustomerId,
        Status = "active",
        Metadata = new()
        {
            ["orgId"] = org.Id.ToString(),
            ["commercialCatalog"] = "4",
            ["commercialConfiguration"] = signup.Fingerprint,
            [DesignPartner.CodeKey] = signup.PartnerCode!,
        },
        Items = new()
        {
            Data =
            [
                new() { Price = new Price { Id = "price_agency" }, Quantity = 3 },
                new() { Price = new Price { Id = "price_ai" }, Quantity = 1 },
                new() { Price = new Price { Id = "price_ai_partner" }, Quantity = 1 },
                new() { Price = new Price { Id = "price_sdi" }, Quantity = 1 },
                new() { Price = new Price { Id = "price_sdi_partner" }, Quantity = 1 },
            ]
        },
    };

    [Theory]
    [InlineData(" partner-test ", "PARTNER-TEST")]
    [InlineData("QUOKKA2026", "QUOKKA2026")]
    [InlineData("abc", null)]
    [InlineData("-PARTNER", null)]
    [InlineData("PARTNER TEST", null)]
    [InlineData(null, null)]
    public void Normalize_AcceptsOnlyTheCodeFormat(string? input, string? expected) =>
        Assert.Equal(expected, DesignPartner.Normalize(input));

    [Fact]
    public void Signup_WithoutCode_KeepsTheFingerprintOfPaidContracts()
    {
        var plain = Partner with { PartnerCode = null };
        Assert.DoesNotContain(nameof(CommercialSignup.PartnerCode), plain.Serialize());
        Assert.NotEqual(plain.Fingerprint, Partner.Fingerprint);
        Assert.Null(Partner.Validate(CommercialCatalogs.Base31));
        Assert.Equal("Invalid partner code", (Partner with { PartnerCode = "partner-test" }).Validate(CommercialCatalogs.Base31));
        Assert.Equal("Invalid offer", new CommercialSignup { PartnerCode = "PARTNER-TEST" }.Validate());
    }

    [Fact]
    public void Quote_PartnerAddsPackagesAndRecordsTheCode()
    {
        var quote = StripeBillingService.Quote(_config, Workspace(Partner), PlanTier.Agency, "success", "cancel", Partner);
        Assert.Equal(new[] { "price_agency", "price_ai", "price_ai_partner", "price_sdi", "price_sdi_partner" },
            quote.LineItems.Select(line => line.Price));
        Assert.Equal(new long?[] { 3, 1, 1, 1, 1 }, quote.LineItems.Select(line => line.Quantity));
        Assert.Equal("PARTNER-TEST", quote.SubscriptionData.Metadata[DesignPartner.CodeKey]);
        Assert.Equal(156.40m, Base31Offer.Total(Partner));
        // Agreement art. 4: 9,80 € per home, AI 10M tokens 23,10 €, SDI 300 documents 56,98 € per VAT number.
        Assert.Equal(3 * 9.80m + 23.10m + 56.98m, Base31Offer.DiscountedTotal(Partner));
    }

    [Fact]
    public void CanSell_RefusesTheCodeWithoutTheProgramOrItsPackagePrices()
    {
        Assert.True(Base31Offer.CanSell(_config, Partner));
        _config["Billing:Base31:Prices:sdi-partner"] = "";
        Assert.False(Base31Offer.CanSell(_config, Partner));
        Assert.True(Base31Offer.CanSell(_config, Partner with { Addons = [CommercialAddon.Ai], VatCount = 0 }));
        _config["Features:DesignPartnerProgram"] = "false";
        Assert.False(Base31Offer.CanSell(_config, Partner with { Addons = [], VatCount = 0 }));
        Assert.True(Base31Offer.CanSell(_config, Partner with { Addons = [], VatCount = 0, PartnerCode = null }));
    }

    [Fact]
    public void Read_RequiresEachPackageWithItsModuleAndTheRecordedCode()
    {
        var org = Workspace(Partner);
        Assert.True(Base31StripePricing.Read(_config, org, Live(org, Partner))!.PartnerPackages);

        var sub = Live(org, Partner);
        sub.Items.Data.RemoveAt(2);
        Assert.Null(Base31StripePricing.Read(_config, org, sub));

        sub = Live(org, Partner);
        sub.Items.Data[4].Quantity = 2;
        Assert.Null(Base31StripePricing.Read(_config, org, sub));

        sub = Live(org, Partner);
        sub.Metadata[DesignPartner.CodeKey] = "OTHER-CODE";
        Assert.Null(Base31StripePricing.Read(_config, org, sub));

        var plain = Partner with { PartnerCode = null };
        var plainOrg = Workspace(plain);
        sub = Live(plainOrg, Partner);
        sub.Metadata["commercialConfiguration"] = plain.Fingerprint;
        sub.Metadata.Remove(DesignPartner.CodeKey);
        Assert.Null(Base31StripePricing.Read(_config, plainOrg, sub));
    }

    [Fact]
    public void Prepare_PartnerModule_IsChangedOnlyByStaff()
    {
        var org = Workspace(Partner);
        var conflict = Assert.Throws<DomainConflictException>(() =>
            CommercialAddonPurchaseService.Prepare(_config, org, CommercialAddon.Sdi, Live(org, Partner), requestedQuantity: 2));
        Assert.Equal("design_partner_change_unavailable", conflict.Code);
    }

    [Fact]
    public void IncludedFor_PartnerPackage_RaisesTheDocumentsOfEachVatNumberTo300()
    {
        Assert.Equal(50, SdiDocumentQuota.IncludedFor(new OrgEntity { CommercialPaidAddonsJson = "[\"sdi\"]" }));
        Assert.Equal(300, SdiDocumentQuota.IncludedFor(new OrgEntity { CommercialPaidAddonsJson = "[\"sdi\",\"sdi-partner\"]" }));
        Assert.Equal(9.80m, DesignPartner.Discounted(14m));
    }
}
