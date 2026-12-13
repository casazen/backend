using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class OrgAddonServiceTests
{
    private static readonly Dictionary<string, string?> Prices = new()
    {
        ["Billing:Addons:revenue:PriceId"] = "price_revenue",
        ["Billing:Addons:revenue:PriceMonthly"] = "29",
        ["Billing:Addons:channels:PriceId"] = "price_channels",
        ["Billing:Addons:channels:PriceMonthly"] = "15",
        ["Billing:Addons:channels:PerPropertyPriceId"] = "price_channels_property",
        ["Billing:Addons:channels:PricePerPropertyMonthly"] = "4",
        ["Billing:Addons:sdi:PriceId"] = "price_sdi",
        ["Billing:Addons:fiscal:PriceId"] = "price_fiscal",
        ["Features:OctorateConnector"] = "true",
        ["Features:FiscalDocumentIssuance"] = "true",
    };

    private sealed class World
    {
        public DbContextOptions<AppDbContext> Options { get; } = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"org-addons-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        public Mock<IStripeBillingService> Stripe { get; } = new();

        public List<string> Calls { get; } = [];

        public Exception? ItemFailure { get; set; }

        public Guid OrgId { get; private set; }

        public IConfiguration Configuration { get; } = new ConfigurationBuilder().AddInMemoryCollection(Prices).Build();

        public static async Task<World> CreateAsync(
            string profile = "owner",
            string tier = "Pro",
            string[]? selected = null,
            string[]? paid = null,
            bool subscribed = true,
            int properties = 3)
        {
            var world = new World();
            var signup = new CommercialSignup
            {
                Profile = profile,
                PlanTier = tier,
                AgencyName = profile == "agency" ? "Agenzia" : null,
                Rooms = profile == "agency" ? 12 : 1,
                Addons = selected ?? [],
            };
            var org = new OrgEntity
            {
                Name = "Org",
                Slug = $"org-{Guid.NewGuid():N}",
                DisplayName = "Org",
                ContactEmail = "o@example.com",
                PlanTier = Enum.Parse<PlanTier>(tier),
                SubscriptionId = subscribed ? "sub_test" : null,
                SubscriptionStatus = subscribed ? SubscriptionStatus.Active : SubscriptionStatus.None,
                CommercialSignupJson = signup.Serialize(),
                CommercialPaymentConfirmed = subscribed,
                CommercialPaidAddonsJson = JsonSerializer.Serialize(paid ?? selected ?? []),
                IsActive = true,
            };
            await using var db = world.NewDb();
            db.Orgs.Add(org);
            for (var i = 0; i < properties; i++)
                db.Properties.Add(new Property { OwnerId = "auth0|owner", OrgId = org.Id, Name = $"P{i}", Address = "A", City = "Rome" });
            await db.SaveChangesAsync();
            world.OrgId = org.Id;

            world.Stripe
                .Setup(s => s.SetSubscriptionMetadataAsync(It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Returns((string subscription, IReadOnlyDictionary<string, string> metadata, CancellationToken _) =>
                {
                    world.Calls.Add($"metadata:{subscription}:{metadata["commercialConfiguration"]}");
                    return Task.CompletedTask;
                });
            world.Stripe
                .Setup(s => s.SetSubscriptionItemQuantityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Returns((string subscription, string price, long quantity, CancellationToken _) =>
                {
                    if (world.ItemFailure is { } failure)
                        throw failure;

                    world.Calls.Add($"item:{subscription}:{price}:{quantity}");
                    return Task.CompletedTask;
                });
            return world;
        }

        public AppDbContext NewDb() => new(Options);

        public OrgAddonService Service(AppDbContext db) =>
            new(db, Stripe.Object, new EntitlementService(db, Configuration), Configuration, NullLogger<OrgAddonService>.Instance);

        public async Task<OrgEntity> OrgAsync()
        {
            await using var db = NewDb();
            return await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == OrgId);
        }

        public string FingerprintWith(CommercialSignup before, string code) => (before with { Addons = [.. before.Addons, code] }).Fingerprint;
    }

    [Fact]
    public async Task ListAsync_ShowsThePriceOfWhatIsNotInThePlan_AndSaysWhatIsAlreadyIncluded()
    {
        var w = await World.CreateAsync(selected: []);

        await using var db = w.NewDb();
        var offers = (await w.Service(db).ListAsync(w.OrgId)).ToDictionary(o => o.Code);

        var revenue = offers["revenue"];
        Assert.Equal((OrgAddonStates.Available, false, 29m, null), (revenue.State, revenue.IncludedInPlan, revenue.PriceMonthly, revenue.PricePerPropertyMonthly));

        var channels = offers["channels"];
        Assert.Equal((15m, 4m), (channels.PriceMonthly, channels.PricePerPropertyMonthly));

        var included = offers["direct-booking"];
        Assert.Equal((OrgAddonStates.Available, true, (decimal?)null), (included.State, included.IncludedInPlan, included.PriceMonthly));

        Assert.Equal((OrgAddonStates.Unavailable, OrgAddonReasons.NotOffered), (offers["crm"].State, offers["crm"].Reason));
        Assert.Equal((OrgAddonStates.Unavailable, OrgAddonReasons.RequiresOther), (offers["sdi"].State, offers["sdi"].Reason));
        Assert.Equal([CommercialAddon.Fiscal], offers["sdi"].Requires);
    }

    [Fact]
    public async Task ListAsync_MarksActiveTheAddonsTheSubscriptionPaysFor_AndNothingIsOfferedWithoutASubscriptionOrOnAnAgency()
    {
        var active = await World.CreateAsync(selected: ["revenue"]);
        await using (var db = active.NewDb())
            Assert.Equal(OrgAddonStates.Active, (await active.Service(db).ListAsync(active.OrgId)).Single(o => o.Code == "revenue").State);

        var unpaid = await World.CreateAsync(subscribed: false);
        await using (var db = unpaid.NewDb())
            Assert.All(await unpaid.Service(db).ListAsync(unpaid.OrgId), o => Assert.Equal(OrgAddonReasons.NoSubscription, o.Reason));

        var starter = await World.CreateAsync(tier: "Starter");
        await using (var db = starter.NewDb())
        {
            var offers = await starter.Service(db).ListAsync(starter.OrgId);
            Assert.All(offers.Where(o => o.Code is not ("fiscal" or "sdi")), o => Assert.Equal(OrgAddonReasons.PlanTooLow, o.Reason));
            Assert.Equal(OrgAddonStates.Available, offers.Single(o => o.Code == "fiscal").State);
            Assert.Equal(OrgAddonReasons.RequiresOther, offers.Single(o => o.Code == "sdi").Reason);
        }

        var agency = await World.CreateAsync(profile: "agency", tier: "Agency");
        await using (var db = agency.NewDb())
            Assert.All(await agency.Service(db).ListAsync(agency.OrgId), o => Assert.Equal(OrgAddonReasons.NotSelfService, o.Reason));
    }

    [Fact]
    public async Task ListAsync_IsEmptyForAnOrgThatNeverWentThroughTheCommercialSignup()
    {
        var w = await World.CreateAsync();
        await using (var db = w.NewDb())
        {
            var org = await db.Orgs.SingleAsync();
            org.CommercialSignupJson = null;
            await db.SaveChangesAsync();
        }

        await using var read = w.NewDb();
        Assert.Empty(await w.Service(read).ListAsync(w.OrgId));
    }

    [Fact]
    public async Task PurchaseAsync_AddsThePriceToTheSubscription_MovesTheFingerprint_AndTurnsTheAddonOn()
    {
        var w = await World.CreateAsync(selected: []);
        var before = CommercialSignup.Read((await w.OrgAsync()).CommercialSignupJson)!;

        await using (var db = w.NewDb())
        {
            var enabled = await w.Service(db).PurchaseAsync(w.OrgId, "revenue");
            Assert.Contains("revenue", enabled);
        }

        Assert.Equal([$"metadata:sub_test:{w.FingerprintWith(before, "revenue")}", "item:sub_test:price_revenue:1"], w.Calls);
        var org = await w.OrgAsync();
        Assert.Equal(["revenue"], CommercialSignup.Read(org.CommercialSignupJson)!.Addons);
        Assert.Equal(["revenue"], JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson!)!);
        Assert.True(CommercialAddon.Grants(org, "revenue"));
    }

    [Fact]
    public async Task PurchaseAsync_AnAddonThePlanIncludes_OnlyTurnsOn_AndChargesNothing()
    {
        var w = await World.CreateAsync(selected: []);

        await using (var db = w.NewDb())
            await w.Service(db).PurchaseAsync(w.OrgId, "direct-booking");

        Assert.Single(w.Calls);
        Assert.StartsWith("metadata:", w.Calls[0]);
        Assert.True(CommercialAddon.Grants(await w.OrgAsync(), "direct-booking"));
    }

    [Fact]
    public async Task PurchaseAsync_TheChannelManager_AlsoAddsOneUnitForEachProperty()
    {
        var w = await World.CreateAsync(selected: [], properties: 3);

        await using (var db = w.NewDb())
            await w.Service(db).PurchaseAsync(w.OrgId, "channels");

        Assert.Equal(["item:sub_test:price_channels:1", "item:sub_test:price_channels_property:3"], w.Calls.Where(c => c.StartsWith("item:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PurchaseAsync_AFailureOnStripe_PutsTheFingerprintBack_AndLeavesTheOrgAsItWas()
    {
        var w = await World.CreateAsync(selected: []);
        var before = await w.OrgAsync();
        w.ItemFailure = new InvalidOperationException("stripe is down");

        await using (var db = w.NewDb())
            await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service(db).PurchaseAsync(w.OrgId, "revenue"));

        var original = CommercialSignup.Read(before.CommercialSignupJson)!;
        Assert.Equal([$"metadata:sub_test:{w.FingerprintWith(original, "revenue")}", $"metadata:sub_test:{original.Fingerprint}"], w.Calls);
        var after = await w.OrgAsync();
        Assert.Equal((before.CommercialSignupJson, before.CommercialPaidAddonsJson), (after.CommercialSignupJson, after.CommercialPaidAddonsJson));
    }

    [Theory]
    [InlineData("revenue", "Pro", "owner", true, typeof(DomainConflictException), "addon_already_active")]
    [InlineData("revenue", "Pro", "owner", false, typeof(DomainConflictException), "addon_no_subscription")]
    [InlineData("revenue", "Starter", "owner", true, typeof(DomainRuleException), "addon_plan_too_low")]
    [InlineData("revenue", "Agency", "agency", true, typeof(DomainRuleException), "addon_not_self_service")]
    [InlineData("crm", "Pro", "owner", true, typeof(DomainRuleException), "addon_not_offered")]
    [InlineData("sdi", "Pro", "owner", true, typeof(DomainRuleException), "addon_requires_other")]
    [InlineData("nope", "Pro", "owner", true, typeof(NotFoundException), "addon_unknown")]
    public async Task PurchaseAsync_RefusesWhatCannotBeBought_WithoutTouchingStripe(
        string code, string tier, string profile, bool subscribed, Type exception, string expected)
    {
        var w = await World.CreateAsync(profile: profile, tier: tier, selected: expected == "addon_already_active" ? [code] : [], subscribed: subscribed);

        await using var db = w.NewDb();
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => w.Service(db).PurchaseAsync(w.OrgId, code));

        Assert.IsType(exception, thrown);
        Assert.Equal(expected, thrown is DomainException domain ? domain.Code : ((NotFoundException)thrown).Code);
        Assert.Empty(w.Calls);
    }
}
