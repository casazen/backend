using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class SegmentConditionPreviewTests
{
    private const string EveryGuest = """{"groups":[]}""";
    private const string MoreThanOneStay = """{"groups":[{"operator":"AND","rules":[{"fieldId":"totalStays","operator":"greaterThan","value":1}]}]}""";
    private const string FromSwitzerlandOrThreeStays = """{"groups":[{"operator":"OR","rules":[{"fieldId":"country","operator":"in","value":["CH"]},{"fieldId":"totalStays","operator":"equals","value":3}]}]}""";

    [Theory]
    [InlineData(EveryGuest, false, 3)]
    [InlineData(EveryGuest, true, 2)]
    [InlineData(MoreThanOneStay, false, 2)]
    [InlineData(MoreThanOneStay, true, 2)]
    [InlineData(FromSwitzerlandOrThreeStays, false, 2)]
    [InlineData(FromSwitzerlandOrThreeStays, true, 1)]
    public async Task UnsavedCondition_CountsWhatTheSavedSegmentCounts(string json, bool onlyCasaA, int expected)
    {
        await using var db = NewDb();
        var (org, casaA, _) = await SeedGuestsAsync(db);
        var condition = JsonSerializer.Deserialize<Condition>(json, JsonSerializerOptions.Web)!;
        var segment = new GuestSegment { OrgId = org, Name = "Gruppo", ConditionJson = JsonSerializer.Serialize(condition) };
        db.GuestSegments.Add(segment);
        await db.SaveChangesAsync();
        var service = NewService(db);
        Guid? propertyId = onlyCasaA ? casaA : null;

        var unsaved = (await service.PreviewConditionReachAsync(condition, new HostScope(org), propertyId)).Reachable;
        var saved = (await service.PreviewReachAsync(segment.Id, new HostScope(org), propertyId)).Reachable;

        Assert.Equal(expected, unsaved);
        Assert.Equal(saved, unsaved);
    }

    [Fact]
    public async Task PropertyScopedCall_CountsOnlyTheGuestsOfThatProperty()
    {
        await using var db = NewDb();
        var (org, casaA, casaB) = await SeedGuestsAsync(db);
        var service = NewService(db);
        var everyGuest = new Condition();

        Assert.Equal(2, (await service.PreviewConditionReachAsync(everyGuest, new HostScope(org), casaA)).Reachable);
        Assert.Equal(2, (await service.PreviewConditionReachAsync(everyGuest, new HostScope(org), casaB)).Reachable);
        Assert.Equal(0, (await service.PreviewConditionReachAsync(everyGuest, new HostScope(org), Guid.NewGuid())).Reachable);
        Assert.Equal(2, (await service.PreviewConditionReachAsync(everyGuest, new HostScope(org, OwnerId: "host-a"), null)).Reachable);
    }

    [Fact]
    public async Task SuppressedCappedAndUnconfirmedGuests_AreNotCounted_AndTheCappedOneStaysEligible()
    {
        await using var db = NewDb();
        var org = Guid.NewGuid();
        CampaignServiceTests.AddContact(db, org, $"ok@{CampaignServiceTests.GuestDomain}");
        CampaignServiceTests.AddContact(db, org, $"unconfirmed@{CampaignServiceTests.GuestDomain}", confirmed: false);
        CampaignServiceTests.AddContact(db, org, $"unsubscribed@{CampaignServiceTests.GuestDomain}");
        CampaignServiceTests.AddContact(db, org, $"legacy@{CampaignServiceTests.GuestDomain}");
        var capped = CampaignServiceTests.AddContact(db, org, $"capped@{CampaignServiceTests.GuestDomain}");
        var now = DateTime.UtcNow;
        db.CampaignDeliveries.AddRange(Enumerable.Range(1, 2).Select(slot => new CampaignDelivery
        {
            OrgId = org,
            CampaignId = Guid.NewGuid(),
            ProfileId = capped.Id,
            ContactId = Guid.NewGuid(),
            Month = now.Year * 100 + now.Month,
            Slot = slot,
            CreatedAt = now,
        }));
        db.SuppressionListEntries.Add(new SuppressionListEntry
        {
            OrgId = org,
            EmailHash = SuppressionService.LegacyEmailHash($"legacy@{CampaignServiceTests.GuestDomain}"),
            Source = "unsubscribe",
        });
        var segment = new GuestSegment { OrgId = org, Name = "Tutti", ConditionJson = JsonSerializer.Serialize(new Condition()) };
        db.GuestSegments.Add(segment);
        await db.SaveChangesAsync();
        await new SuppressionService(db, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>())
            .AddToSuppressionListAsync(org, $"unsubscribed@{CampaignServiceTests.GuestDomain}", "unsubscribe");
        var service = NewService(db);

        Assert.Equal(new AudienceReach(1, 2, 5), await service.PreviewConditionReachAsync(new Condition(), new HostScope(org), null));
        Assert.Equal(new AudienceReach(1, 2, 5), await service.PreviewReachAsync(segment.Id, new HostScope(org), null));
    }

    [Theory]
    [InlineData("passportNumber", "equals")]
    [InlineData("totalStays", "contains")]
    [InlineData("channel", "equals")]
    public async Task InvalidCondition_IsRefusedAndCountsNobody(string fieldId, string @operator)
    {
        await using var db = NewDb();
        var (org, _, _) = await SeedGuestsAsync(db);
        var rule = new ConditionRule { FieldId = fieldId, Operator = @operator, Value = "1" };
        var condition = new Condition { Groups = [new ConditionGroup { Rules = [rule] }] };

        Assert.False(MarketingSegmentRules.IsValid(condition, new ConditionEvaluator(Mock.Of<ILogger<ConditionEvaluator>>())));
        Assert.Equal(new AudienceReach(0, 0, 0), await NewService(db).PreviewConditionReachAsync(condition, new HostScope(org), null));
    }

    [Fact]
    public async Task GuestsWithoutConsentOrAnAddress_CountAmongTheGroupButNotAmongTheRecipients()
    {
        await using var db = NewDb();
        var (org, casaA, _) = await SeedGuestsAsync(db);
        var noConsent = CampaignServiceTests.AddContact(db, org, $"dario@{CampaignServiceTests.GuestDomain}");
        noConsent.TotalStays = 4;
        noConsent.PropertyIdsJson = JsonSerializer.Serialize(new[] { casaA });
        var contact = db.GuestContacts.Local.Single(c => c.GuestCrmProfileId == noConsent.Id);
        contact.LegalBasis = GuestContactLegalBasis.ServiceOnly;
        db.GuestCrmProfiles.Add(new GuestCrmProfile
        {
            OrgId = org,
            CompositeKeyHash = "no-address",
            TotalStays = 2,
            PropertyIdsJson = JsonSerializer.Serialize(new[] { casaA }),
        });
        db.GuestCrmProfiles.Add(new GuestCrmProfile
        {
            OrgId = org,
            CompositeKeyHash = "merged",
            TotalStays = 5,
            MergedIntoProfileId = noConsent.Id,
            PropertyIdsJson = JsonSerializer.Serialize(new[] { casaA }),
        });
        await db.SaveChangesAsync();
        var moreThanOneStay = JsonSerializer.Deserialize<Condition>(MoreThanOneStay, JsonSerializerOptions.Web)!;
        var segment = new GuestSegment { OrgId = org, Name = "Ritorni", ConditionJson = JsonSerializer.Serialize(moreThanOneStay) };
        db.GuestSegments.Add(segment);
        await db.SaveChangesAsync();
        var service = NewService(db);

        Assert.Equal(new AudienceReach(2, 2, 4), await service.PreviewConditionReachAsync(moreThanOneStay, new HostScope(org), null));
        Assert.Equal(new AudienceReach(2, 2, 4), await service.PreviewReachAsync(segment.Id, new HostScope(org), casaA));
        Assert.Equal(new AudienceReach(0, 0, 0), await service.PreviewConditionReachAsync(moreThanOneStay, new HostScope(org), Guid.NewGuid()));
    }

    /// <summary>
    /// A welcome lead and a guest whose only booking is still to come have no stay: «guests of the last 60 days» does not count them, whatever
    /// placeholder date their profile holds, and «with a stay coming» counts the guest with the future booking only, not the lead.
    /// </summary>
    [Fact]
    public async Task RecentGuestsAndUpcomingStage_LeadsAreNeither_FutureBookerIsUpcoming_Test()
    {
        await using var db = NewDb();
        var org = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var recent = CampaignServiceTests.AddContact(db, org, "recent@example.com");
        recent.TotalStays = 1;
        recent.FirstStayAt = recent.LastStayAt = now.AddDays(-10);
        var lead = CampaignServiceTests.AddContact(db, org, "lead@example.com");
        lead.FirstStayAt = lead.LastStayAt = now.AddDays(-1);
        var future = CampaignServiceTests.AddContact(db, org, "future@example.com");
        future.FirstStayAt = future.LastStayAt = now.AddDays(-1);
        var guest = new Guest { OrgId = org, FirstName = "Futuro", LastName = "Ospite", Email = "future@example.com", GuestCrmProfileId = future.Id };
        db.Guests.Add(guest);
        db.Bookings.Add(new Booking
        {
            OrgId = org,
            GuestId = guest.Id,
            PropertyId = Guid.NewGuid(),
            Status = BookingStatus.Confirmed,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(20),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(23),
        });
        await db.SaveChangesAsync();
        var service = NewService(db);
        Condition Rule(string field, string op, params string[] args) =>
            new() { Version = "1", Groups = [new ConditionGroup { Operator = "AND", Rules = [new ConditionRule { FieldId = field, Operator = op, Value = args }] }] };

        Assert.Equal(1, (await service.PreviewConditionReachAsync(Rule("lastStayAt", "inLast", "60"), new HostScope(org), null)).Matching);
        Assert.Equal(1, (await service.PreviewConditionReachAsync(Rule("stage", "in", "upcoming"), new HostScope(org), null)).Matching);
        Assert.Equal(2, (await service.PreviewConditionReachAsync(Rule("stage", "notIn", "upcoming"), new HostScope(org), null)).Matching);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static CampaignService NewService(AppDbContext db) =>
        CampaignServiceTests.NewService(db, Mock.Of<IEmailService>(), CampaignServiceTests.Links());

    private static async Task<(Guid OrgId, Guid CasaA, Guid CasaB)> SeedGuestsAsync(AppDbContext db)
    {
        var org = Guid.NewGuid();
        var casaA = new Property { OrgId = org, OwnerId = "host-a", Name = "Casa A" };
        var casaB = new Property { OrgId = org, OwnerId = "host-b", Name = "Casa B" };
        db.Properties.AddRange(casaA, casaB);
        AddGuest(db, org, $"anna@{CampaignServiceTests.GuestDomain}", 3, "IT", casaA.Id);
        AddGuest(db, org, $"bruno@{CampaignServiceTests.GuestDomain}", 1, "CH", casaB.Id);
        AddGuest(db, org, $"carla@{CampaignServiceTests.GuestDomain}", 2, "IT", casaA.Id, casaB.Id);
        await db.SaveChangesAsync();
        return (org, casaA.Id, casaB.Id);
    }

    private static void AddGuest(AppDbContext db, Guid orgId, string email, int stays, string country, params Guid[] properties)
    {
        var profile = CampaignServiceTests.AddContact(db, orgId, email);
        profile.TotalStays = stays;
        profile.Country = country;
        profile.PropertyIdsJson = JsonSerializer.Serialize(properties);
        var contact = db.GuestContacts.Local.Single(c => c.GuestCrmProfileId == profile.Id);
        db.GuestContactSources.AddRange(properties.Select(property =>
            new GuestContactSource { OrgId = orgId, GuestContactId = contact.Id, PropertyId = property }));
    }
}
