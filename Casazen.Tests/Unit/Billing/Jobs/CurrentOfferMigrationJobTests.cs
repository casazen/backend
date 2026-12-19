using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Billing.Jobs;
using Casazen.Infrastructure.Billing.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using SubscriptionStatus = Casazen.Core.Entities.Enums.SubscriptionStatus;
using Xunit;

namespace Casazen.Tests.Unit.Billing.Jobs;

public sealed class CurrentOfferMigrationJobTests
{
    private sealed class Flags(params string[] on) : IFeatureFlags
    {
        public bool IsEnabled(string flag) => on.Contains(flag);
    }

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly CurrentOfferStripe _stripe = new();

    private static IConfiguration Config(Guid? partner = null) => CurrentOfferStripe.Config(partner);

    private CurrentOfferMigrationJob Job(IConfiguration config, bool on = true) =>
        new(_db, config, on ? new Flags(FeatureFlags.CurrentOfferOnly) : new Flags(), NullLogger<CurrentOfferMigrationJob>.Instance, _stripe.Client.Object);

    private async Task<Casazen.Core.Entities.Org> PayingOrgAsync(PlanTier tier, string paid, int properties, string price = "price_old_agency", string usage = "licensed")
    {
        var org = new Casazen.Core.Entities.Org
        {
            Slug = "org",
            Name = "Agenzia di prova",
            OrgType = OrgType.Host,
            PlanTier = tier,
            CommercialCatalog = CommercialCatalogs.Addons2026,
            SubscriptionId = "sub_org",
            StripeCustomerId = "cus_org",
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialPaymentConfirmed = true,
            CommercialPaidAddonsJson = paid,
            IsAgency = tier == PlanTier.Agency,
        };
        _db.Orgs.Add(org);
        for (var n = 0; n < properties + 1; n++)
            _db.Properties.Add(new Casazen.Core.Entities.Property { OrgId = org.Id, OwnerId = "owner", IsPaused = n == properties });
        await _db.SaveChangesAsync();
        _stripe.Subscribe(org.Id, price, usage);
        return org;
    }

    [Fact]
    public async Task ExecuteAsync_FlagOff_LeavesEveryWorkspaceOnItsOffer()
    {
        var org = await PayingOrgAsync(PlanTier.Agency, """["ai"]""", 3);

        var result = await Job(Config(), on: false).ExecuteAsync(CancellationToken.None);

        Assert.Equal(new CurrentOfferMigrationResult(0, 0), result);
        Assert.Empty(_stripe.Updates);
        Assert.Equal(CommercialCatalogs.Addons2026, (await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id)).CommercialCatalog);
    }

    [Fact]
    public async Task ExecuteAsync_DesignPartnerAgency_MovesToBaseWithThirtyPercentFromTheNextRenewal()
    {
        var org = await PayingOrgAsync(PlanTier.Agency, """["ai","channels","crm","sdi"]""", 4, usage: "metered");

        var result = await Job(Config(partner: org.Id)).ExecuteAsync(CancellationToken.None);

        Assert.Equal(new CurrentOfferMigrationResult(1, 0), result);
        var update = Assert.Single(_stripe.Updates);
        Assert.Equal("none", update.ProrationBehavior);
        Assert.Equal([("si_plan", true, true), ("si_crm", true, (bool?)null)],
            update.Items.Where(i => i.Deleted == true).Select(i => (i.Id, i.Deleted == true, i.ClearUsage)));
        Assert.Equal([("price_base_agency", 4L), ("price_base_ai", 1L), ("price_base_sdi", 1L)],
            update.Items.Where(i => i.Deleted != true).Select(i => (i.Price, i.Quantity ?? 0)));
        Assert.Equal(CurrentOfferTransition.DesignPartnerCoupon, Assert.Single(update.Discounts).Coupon);
        Assert.Equal("4", update.Metadata["commercialCatalog"]);
        Assert.Equal("", update.Metadata["agencyBilling"]);

        var moved = await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id);
        var signup = CommercialSignup.Read(moved.CommercialSignupJson)!;
        Assert.Equal(signup.Fingerprint, update.Metadata["commercialConfiguration"]);
        Assert.Equal((CommercialCatalogs.Base31, PlanTier.Agency, 4, 1, true), (moved.CommercialCatalog, moved.PlanTier,
            moved.CommercialRoomAllowance, moved.CommercialVatAllowance, moved.CommercialPaymentConfirmed));
        Assert.Equal("""["ai","sdi"]""", moved.CommercialPaidAddonsJson);
    }

    [Fact]
    public async Task ExecuteAsync_MeteredItemOnFlexibleBillingMode_IsRemovedWithoutClearingUsage()
    {
        var org = await PayingOrgAsync(PlanTier.Agency, """["ai"]""", 2, usage: "metered");
        _stripe.Live.BillingMode = new SubscriptionBillingMode { Type = "flexible" };

        var result = await Job(Config()).ExecuteAsync(CancellationToken.None);

        Assert.Equal(new CurrentOfferMigrationResult(1, 0), result);
        Assert.All(Assert.Single(_stripe.Updates).Items.Where(i => i.Deleted == true), item => Assert.Null(item.ClearUsage));
        Assert.Equal(CommercialCatalogs.Base31, (await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id)).CommercialCatalog);
    }

    [Fact]
    public void IdempotencyKey_RequestWithoutClearUsage_DiffersFromTheRefusedRequest()
    {
        SubscriptionUpdateOptions Request(bool? clearUsage) => new()
        {
            Items =
            [
                new SubscriptionItemOptions { Id = "si_old", Deleted = true, ClearUsage = clearUsage },
                new SubscriptionItemOptions { Price = "price_base_agency", Quantity = 1 },
            ],
            ProrationBehavior = "none",
            Metadata = new Dictionary<string, string> { ["orgId"] = "org" },
        };

        Assert.NotEqual(CurrentOfferMigrationJob.IdempotencyKey("sub_1", Request(true)),
            CurrentOfferMigrationJob.IdempotencyKey("sub_1", Request(null)));
        Assert.Equal(CurrentOfferMigrationJob.IdempotencyKey("sub_1", Request(null)),
            CurrentOfferMigrationJob.IdempotencyKey("sub_1", Request(null)));
    }

    [Fact]
    public async Task ExecuteAsync_HostOnPro_PaysTheFirstHomeAndTheExtraHomesWithoutDiscount()
    {
        var org = await PayingOrgAsync(PlanTier.Pro, """["revenue"]""", 3, price: "price_old_pro");

        await Job(Config()).ExecuteAsync(CancellationToken.None);

        var update = Assert.Single(_stripe.Updates);
        Assert.Null(update.Discounts);
        Assert.Equal([("price_base_host", 1L), ("price_base_extra", 2L)],
            update.Items.Where(i => i.Deleted != true).Select(i => (i.Price, i.Quantity ?? 0)));
        var moved = await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id);
        Assert.Equal((PlanTier.Starter, 3, "[]"), (moved.PlanTier, moved.CommercialRoomAllowance, moved.CommercialPaidAddonsJson));
    }

    [Theory]
    [InlineData(SubscriptionStatus.PastDue, "past_due")]
    [InlineData(SubscriptionStatus.Incomplete, "incomplete")]
    [InlineData(SubscriptionStatus.Unpaid, "unpaid")]
    public async Task ExecuteAsync_SubscriptionNotYetPaid_WaitsForTheNextRunWithoutDroppingIt(SubscriptionStatus status, string stripeStatus)
    {
        var org = await PayingOrgAsync(PlanTier.Agency, """["ai"]""", 2);
        org.SubscriptionStatus = status;
        org.CommercialPaymentConfirmed = false;
        await _db.SaveChangesAsync();
        _stripe.Live.Status = stripeStatus;

        var result = await Job(Config()).ExecuteAsync(CancellationToken.None);

        Assert.Equal(new CurrentOfferMigrationResult(0, 1), result);
        Assert.Empty(_stripe.Updates);
        var kept = await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id);
        Assert.Equal((CommercialCatalogs.Addons2026, """["ai"]"""), (kept.CommercialCatalog, kept.CommercialPaidAddonsJson));
    }

    [Fact]
    public async Task ExecuteAsync_UnpaidSelectionOfAnEarlierOffer_IsDroppedSoTheOwnerChoosesAgain()
    {
        var org = new Casazen.Core.Entities.Org
        {
            Slug = "draft",
            Name = "Bozza",
            OrgType = OrgType.Host,
            PlanTier = PlanTier.Pro,
            CommercialCatalog = CommercialCatalogs.Legacy,
            CommercialSignupJson = new CommercialSignup { Profile = "owner", PlanTier = "Pro" }.Serialize(),
        };
        var supplier = new Casazen.Core.Entities.Org { Slug = "supplier", Name = "Fornitore", OrgType = OrgType.Supplier, CommercialCatalog = CommercialCatalogs.Addons2026 };
        _db.Orgs.AddRange(org, supplier);
        await _db.SaveChangesAsync();

        await Job(Config()).ExecuteAsync(CancellationToken.None);

        var moved = await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id);
        Assert.Equal((CommercialCatalogs.Base31, PlanTier.Starter, (string?)null), (moved.CommercialCatalog, moved.PlanTier, moved.CommercialSignupJson));
        Assert.Equal(CommercialCatalogs.Addons2026, (await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == supplier.Id)).CommercialCatalog);
        Assert.Empty(_stripe.Updates);
    }

    [Fact]
    public async Task ExecuteAsync_ActiveWithoutStripeSubscription_KeepsItsAccess()
    {
        var org = new Casazen.Core.Entities.Org
        {
            Slug = "manual",
            Name = "Attiva a mano",
            OrgType = OrgType.Host,
            PlanTier = PlanTier.Scale,
            CommercialCatalog = CommercialCatalogs.Addons2026,
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialPaymentConfirmed = true,
            CommercialPaidAddonsJson = """["ai"]""",
        };
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync();

        var result = await Job(Config()).ExecuteAsync(CancellationToken.None);

        Assert.Equal(new CurrentOfferMigrationResult(0, 1), result);
        Assert.Equal(CommercialCatalogs.Addons2026, (await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id)).CommercialCatalog);
    }
}
