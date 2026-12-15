using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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

            return world;
        }

        public AppDbContext NewDb() => new(Options);

        public OrgAddonService Service(AppDbContext db) =>
            new(db, new EntitlementService(db, Configuration), Configuration, new CommercialAddonPurchaseService(db, Configuration));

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
        Assert.Equal((OrgAddonStates.Active, true, (decimal?)null), (included.State, included.IncludedInPlan, included.PriceMonthly));

        Assert.Equal((OrgAddonStates.Unavailable, OrgAddonReasons.NotOffered), (offers["crm"].State, offers["crm"].Reason));
        Assert.Equal((OrgAddonStates.Unavailable, OrgAddonReasons.RequiresOther), (offers["sdi"].State, offers["sdi"].Reason));
        Assert.Equal([CommercialAddon.Fiscal], offers["sdi"].Requires);
    }

    [Fact]
    public async Task ListAsync_OffersAccordingToSubscriptionAndTier()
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
            Assert.Equal(OrgAddonStates.Active, (await agency.Service(db).ListAsync(agency.OrgId)).Single(o => o.Code == CommercialAddon.Fiscal).State);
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

}
