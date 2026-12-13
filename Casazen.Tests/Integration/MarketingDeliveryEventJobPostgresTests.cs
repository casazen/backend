using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Casazen.Web.BackgroundJobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class MarketingDeliveryEventJobPostgresTests
{
    // A real domain: an example.com address is never sent to, so a send test with it would pass even if the suppression were ignored.
    private const string Address = $"ospite.rimbalzato@{CampaignServiceTests.GuestDomain}";

    [Theory]
    [InlineData("email.complained", """{}""", MarketingDeliveryOutcome.Complained)]
    [InlineData("email.suppressed", """{"suppressed":{"type":"OnAccountSuppressionList"}}""", MarketingDeliveryOutcome.ProviderSuppressed)]
    [InlineData("email.bounced", """{"bounce":{"type":"Permanent","subType":"Suppressed"}}""", MarketingDeliveryOutcome.HardBounce)]
    [InlineData("email.bounced", """{"bounce":{"type":"permanent"}}""", MarketingDeliveryOutcome.HardBounce)]
    [InlineData("email.bounced", """{"bounce":{"type":"Transient"}}""", MarketingDeliveryOutcome.SoftBounce)]
    [InlineData("email.bounced", """{"bounce":{"type":"Undetermined"}}""", MarketingDeliveryOutcome.SoftBounce)]
    [InlineData("email.bounced", """{}""", MarketingDeliveryOutcome.SoftBounce)]
    [InlineData("email.bounced", """{"bounce":"Permanent"}""", MarketingDeliveryOutcome.SoftBounce)]
    public void Classify_TheEventsThatChangeTheDelivery(string type, string data, MarketingDeliveryOutcome expected)
    {
        using var document = JsonDocument.Parse(data);

        Assert.Equal(expected, MarketingDeliveryEventJob.Classify(type, document.RootElement));
    }

    [Theory]
    [InlineData("email.opened")]
    [InlineData("email.clicked")]
    [InlineData("email.delivered")]
    [InlineData("email.sent")]
    [InlineData("contact.created")]
    [InlineData(null)]
    public void Classify_OpensClicksAndOtherEvents_ChangeNothing(string? type)
    {
        using var document = JsonDocument.Parse("""{"click":{"userAgent":"Mozilla/5.0"}}""");

        Assert.Null(MarketingDeliveryEventJob.Classify(type, document.RootElement));
    }

    [PostgresFact]
    public async Task Complaint_SuppressesTheAddressInTheDeliveryOrg_AndFlagsTheContactAsUndeliverable()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var world = await SeedAsync(database);

        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.Complained);

        await using var db = database.CreateContext();
        var contact = await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == world.ContactId);
        Assert.True(contact.IsSuppressed);
        Assert.Equal(CrmContactRules.SuppressionSourceComplaint, contact.SuppressedSource);
        Assert.Equal(CrmContactRules.ReasonUndeliverable, CrmReachability.DoubleOptIn.ReachabilityReason(contact));
        Assert.False(CrmReachability.DoubleOptIn.CanReceiveMarketing(contact));
        Assert.True(await Suppression(db).IsSuppressedAsync(world.OrgId, Address));
        var entry = await db.SuppressionListEntries.AsNoTracking().SingleAsync(e => e.OrgId == world.OrgId);
        Assert.Equal(CrmContactRules.SuppressionSourceComplaint, entry.Source);
        Assert.False((await db.CampaignDeliveries.AsNoTracking().SingleAsync(d => d.Id == world.DeliveryId)).Bounced);
    }

    [PostgresFact]
    public async Task Complaint_DoesNotSuppressTheSameAddressInAnotherOrg()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var world = await SeedAsync(database);
        var other = await SeedAsync(database);

        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.Complained);

        await using var db = database.CreateContext();
        Assert.False(await Suppression(db).IsSuppressedAsync(other.OrgId, Address));
        Assert.False((await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == other.ContactId)).IsSuppressed);
    }

    [PostgresFact]
    public async Task PermanentBounce_Suppresses_ASoftBounceOnlyMarksTheDeliveryNotDelivered()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var hard = await SeedAsync(database);
        var soft = await SeedAsync(database);

        await RunAsync(database, hard.DeliveryId, MarketingDeliveryOutcome.HardBounce);
        await RunAsync(database, soft.DeliveryId, MarketingDeliveryOutcome.SoftBounce);

        await using var db = database.CreateContext();
        Assert.True((await db.CampaignDeliveries.AsNoTracking().SingleAsync(d => d.Id == hard.DeliveryId)).Bounced);
        Assert.True((await db.CampaignDeliveries.AsNoTracking().SingleAsync(d => d.Id == soft.DeliveryId)).Bounced);
        var bounced = await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == hard.ContactId);
        Assert.Equal((true, CrmContactRules.SuppressionSourceBounce), (bounced.IsSuppressed, bounced.SuppressedSource));
        Assert.False((await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == soft.ContactId)).IsSuppressed);
        Assert.False(await Suppression(db).IsSuppressedAsync(soft.OrgId, Address));
    }

    [PostgresFact]
    public async Task ProviderSuppressed_MarksTheDeliveryNotDelivered_AndSuppressesTheContactInThatOrgOnly()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var world = await SeedAsync(database);
        var other = await SeedAsync(database);

        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.ProviderSuppressed);

        await using var db = database.CreateContext();
        Assert.True((await db.CampaignDeliveries.AsNoTracking().SingleAsync(d => d.Id == world.DeliveryId)).Bounced);
        var contact = await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == world.ContactId);
        Assert.Equal((true, CrmContactRules.SuppressionSourceProvider), (contact.IsSuppressed, contact.SuppressedSource));
        Assert.False(await Suppression(db).IsSuppressedAsync(other.OrgId, Address));
    }

    [PostgresFact]
    public async Task UnknownDelivery_OrErasedContact_ChangesNothing()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var world = await SeedAsync(database);

        await RunAsync(database, Guid.NewGuid(), MarketingDeliveryOutcome.Complained);
        await using (var db = database.CreateContext())
        {
            Assert.Empty(await db.SuppressionListEntries.AsNoTracking().ToListAsync());
            await db.GuestContacts.Where(c => c.Id == world.ContactId).ExecuteDeleteAsync();
        }

        var log = new Mock<Microsoft.Extensions.Logging.ILogger<MarketingDeliveryEventJob>>();
        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.HardBounce, log.Object);

        await using var verify = database.CreateContext();
        Assert.Empty(await verify.SuppressionListEntries.AsNoTracking().ToListAsync());
        Assert.True((await verify.CampaignDeliveries.AsNoTracking().SingleAsync(d => d.Id == world.DeliveryId)).Bounced);
        Assert.DoesNotContain(log.Invocations, i => i.Arguments.Any(a => a?.ToString()?.Contains("ospite.rimbalzato", StringComparison.OrdinalIgnoreCase) == true));
    }

    [PostgresFact]
    public async Task SameOutcomeTwice_LeavesOneSuppressionEntry()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var world = await SeedAsync(database);

        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.Complained);
        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.Complained);
        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.HardBounce);

        await using var db = database.CreateContext();
        var entry = await db.SuppressionListEntries.AsNoTracking().SingleAsync(e => e.OrgId == world.OrgId);
        Assert.Equal(CrmContactRules.SuppressionSourceComplaint, entry.Source);
        Assert.Equal(
            CrmContactRules.SuppressionSourceComplaint,
            (await db.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == world.ContactId)).SuppressedSource);
    }

    [PostgresFact]
    public async Task SendCampaign_SkipsAContactSuppressedByAComplaint()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var world = await SeedAsync(database);
        await RunAsync(database, world.DeliveryId, MarketingDeliveryOutcome.Complained);
        var segment = new GuestSegment { OrgId = world.OrgId, Name = "All", ConditionJson = """{"Version":"1.0","Groups":[]}""" };
        var campaign = new Campaign
        {
            OrgId = world.OrgId,
            SegmentId = segment.Id,
            Subject = "Offerta",
            Body = "<p>Offerta</p>",
            Status = CampaignStatus.Scheduled,
            ScheduledAt = DateTime.UtcNow.AddMinutes(-1),
        };
        await using (var db = database.CreateContext())
        {
            db.GuestSegments.Add(segment);
            db.Campaigns.Add(campaign);
            CampaignServiceTests.AddContact(db, world.OrgId, $"ospite.raggiungibile@{CampaignServiceTests.GuestDomain}");
            await db.SaveChangesAsync();
        }

        var recipients = new List<string>();
        var sender = new Mock<IEmailService>();
        sender.Setup(s => s.SendCampaignEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<string?>()))
            .Callback<string, string, string, IReadOnlyDictionary<string, string>, string?, Guid, string?>((to, _, _, _, _, _, _) => recipients.Add(to))
            .ReturnsAsync(EmailSendResult.Sent());
        await using (var db = database.CreateContext())
            await CampaignServiceTests.NewService(db, sender.Object, CampaignServiceTests.Links()).SendCampaignAsync(campaign.Id);

        Assert.Equal([$"ospite.raggiungibile@{CampaignServiceTests.GuestDomain}"], recipients);
    }

    private static async Task RunAsync(
        PostgresTestDatabase database,
        Guid deliveryId,
        MarketingDeliveryOutcome outcome,
        Microsoft.Extensions.Logging.ILogger<MarketingDeliveryEventJob>? logger = null)
    {
        await using var db = database.CreateContext();
        var tenant = new Mock<IBackgroundTenantScope>();
        var job = new MarketingDeliveryEventJob(db, Suppression(db), tenant.Object, logger ?? NullLogger<MarketingDeliveryEventJob>.Instance);
        await job.RunAsync(deliveryId, outcome, CancellationToken.None);
        if (await db.CampaignDeliveries.AsNoTracking().AnyAsync(d => d.Id == deliveryId))
            tenant.Verify(t => t.EnterOrg(It.Is<Guid>(id => id != Guid.Empty)), Times.Once);
        else
            tenant.Verify(t => t.EnterOrg(It.IsAny<Guid>()), Times.Never);
    }

    private static SuppressionService Suppression(AppDbContext db) =>
        new(db, CrmTestIndex.Create(), NullLogger<SuppressionService>.Instance);

    private static async Task<(Guid OrgId, Guid ContactId, Guid DeliveryId)> SeedAsync(PostgresTestDatabase database)
    {
        var org = new OrgEntity
        {
            Name = "Marketing",
            DisplayName = "Marketing",
            Slug = $"marketing-{Guid.NewGuid():N}",
            ContactEmail = "host@example.test",
            IsActive = true,
        };
        await using var db = database.CreateContext();
        db.Orgs.Add(CommercialTestWorkspace.Activate(org, "crm"));
        var profile = new GuestCrmProfile { OrgId = org.Id, CompositeKeyHash = Guid.NewGuid().ToString("N") };
        db.GuestCrmProfiles.Add(profile);
        var contact = new GuestContact
        {
            OrgId = org.Id,
            GuestCrmProfileId = profile.Id,
            Channel = GuestContactChannel.Email,
            Value = Address,
            ValueHash = CrmTestIndex.Create().Hash(ShowcaseBookingRules.NormalizeEmail(Address)),
            LegalBasis = GuestContactLegalBasis.Consent,
            Confirmation = GuestContactConfirmation.Confirmed,
        };
        db.GuestContacts.Add(contact);
        var delivery = new CampaignDelivery
        {
            OrgId = org.Id,
            CampaignId = Guid.NewGuid(),
            ProfileId = profile.Id,
            ContactId = contact.Id,
            Month = 202612,
            Slot = 1,
            CreatedAt = DateTime.UtcNow,
            Status = "Sent",
        };
        db.CampaignDeliveries.Add(delivery);
        await db.SaveChangesAsync();
        return (org.Id, contact.Id, delivery.Id);
    }
}
