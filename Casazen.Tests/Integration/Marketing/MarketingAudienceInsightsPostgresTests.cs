using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Integration;

/// <summary>
/// The fields read from the stays and the contacts of a person (trip type, channel, season, spending band, origin, state of the e-mail address, a
/// stay to come) select in PostgreSQL the people the rules select in memory; the reasons of an audience add up to the people it selects and give
/// the numbers of the count; the system groups are written once per key, also by two requests together.
/// </summary>
public class MarketingAudienceInsightsPostgresTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 8, 0, 0, TimeSpan.Zero);

    private static readonly DateTime Today = new(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc);

    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateMigratedAsync("insights");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private sealed record World(Guid OrgId, Guid First, Guid Second);

    [PostgresFact]
    public async Task InsightFields_EveryValueAndRandomConditions_SelectWhatTheRulesInMemorySelect_Test()
    {
        var world = await SeedAsync();
        var clock = new FakeTimeProvider(Now);
        await using var db = _database!.CreateContext();
        var facts = await FactsAsync(db, world.OrgId, clock);
        var query = new MarketingAudienceQuery(db, clock);
        var scope = new HostScope(world.OrgId);

        var conditions = EdgeConditions(world).Concat(RandomConditions(world, 200)).ToList();
        foreach (var condition in conditions)
        {
            var expected = facts.Count(fact => MatchesInMemory(condition, fact));
            var counts = await query.CountAsync(condition, scope, null, CancellationToken.None);
            Assert.True(expected == counts.Matching, $"{JsonSerializer.Serialize(condition)}: memory {expected}, SQL {counts.Matching}");
        }

        Assert.Contains(conditions, condition => facts.Count(fact => MatchesInMemory(condition, fact)) > 0);
        foreach (var system in MarketingSystemSegments.Fixed.Where(segment => segment.Key is "families" or "couples" or "otaBookers" or "awaitingConfirmation"))
            Assert.True(facts.Count(fact => MatchesInMemory(system.Condition, fact)) > 0, system.Key);
    }

    [PostgresFact]
    public async Task Reasons_AddUpToTheMatchingPeopleAndGiveTheNumbersOfTheCount_Test()
    {
        var world = await SeedAsync();
        var clock = new FakeTimeProvider(Now);
        await using var db = _database!.CreateContext();
        var query = new MarketingAudienceQuery(db, clock);
        var breakdown = new MarketingAudienceReasonBreakdown(
            db, clock, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance), Microsoft.Extensions.Options.Options.Create(new Core.Options.GdprOptions()));
        var all = new Condition { Version = "1", Groups = [] };

        foreach (var condition in new[] { all }.Concat(MarketingSystemSegments.For([world.First, world.Second]).Select(segment => segment.Condition)))
        {
            foreach (var propertyId in new Guid?[] { null, world.First })
            {
                var counts = await query.CountAsync(condition, new HostScope(world.OrgId), propertyId, CancellationToken.None);
                var reasons = await breakdown.BreakdownAsync(condition, new HostScope(world.OrgId), propertyId, CancellationToken.None);
                var label = JsonSerializer.Serialize(condition) + " " + propertyId;
                Assert.True(counts.Matching == reasons.Matching, label);
                Assert.True(reasons.Reasons.Values.Sum() == reasons.Matching, label);
                Assert.True(counts.Reachable == reasons.Reachable, label);
                Assert.True(counts.Eligible == reasons.Eligible, label);
                Assert.Equal(CrmContactRules.AudienceReasons.Order(), reasons.Reasons.Keys.Order());
            }
        }

        var everyone = await breakdown.BreakdownAsync(all, new HostScope(world.OrgId), null, CancellationToken.None);
        foreach (var reason in new[]
                 {
                     CrmContactRules.ReasonReachable, CrmContactRules.ReasonCapped, CrmContactRules.ReasonNotConfirmed, CrmContactRules.ReasonNoBasis,
                     CrmContactRules.ReasonOtaForward, CrmContactRules.ReasonTestAddress, CrmContactRules.ReasonSuppressed, CrmContactRules.ReasonNoEmail,
                 })
            Assert.True(everyone.Reasons[reason] > 0, reason);
        Assert.False(everyone.ConsentCollectionActive);
    }

    [PostgresFact]
    public async Task SystemGroups_AreWrittenOncePerKey_InTheLanguageOfTheOrg_AlsoByTwoRequestsTogether_Test()
    {
        var world = await SeedAsync();
        var clock = new FakeTimeProvider(Now);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var db = _database!.CreateContext();
            await Service(db, clock).EnsureAsync(world.OrgId, CancellationToken.None);
        }));

        await using (var db = _database!.CreateContext())
        {
            var rows = await db.GuestSegments.IgnoreQueryFilters().AsNoTracking().Where(s => s.OrgId == world.OrgId && s.SystemKey != null).ToListAsync();
            Assert.Equal(MarketingSystemSegments.Fixed.Count + 2, rows.Count);
            Assert.Equal(rows.Count, rows.Select(s => s.SystemKey).Distinct().Count());
            Assert.Equal("Ospiti degli ultimi 60 giorni", rows.Single(s => s.SystemKey == "recent60").Name);
            Assert.Equal("Ospiti di Trullo", rows.Single(s => s.SystemKey == MarketingSystemSegments.PropertyKey(world.First)).Name);
            Assert.DoesNotContain(rows, s => s.Name == s.SystemKey);
            Assert.All(rows, s => Assert.True(MarketingSegmentRules.IsValid(GuestSegmentScope.ConditionOf(s)!, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance))));

            var before = rows.ToDictionary(s => s.SystemKey!, s => s.Id);
            var keys = await Service(db, clock).EnsureAsync(world.OrgId, CancellationToken.None);
            var after = await db.GuestSegments.IgnoreQueryFilters().AsNoTracking().Where(s => s.OrgId == world.OrgId && s.SystemKey != null)
                .ToDictionaryAsync(s => s.SystemKey!, s => s.Id);
            Assert.Equal(before, after);
            Assert.Equal(before.Keys.Order(), keys.Order());
        }

        await using (var db = _database!.CreateContext())
        {
            var used = await db.GuestSegments.IgnoreQueryFilters().SingleAsync(s => s.OrgId == world.OrgId && s.SystemKey == MarketingSystemSegments.PropertyKey(world.First));
            db.Campaigns.Add(new Campaign { OrgId = world.OrgId, SegmentId = used.Id, Subject = "Prova", Body = "<p>Prova</p>", Status = CampaignStatus.Draft });
            foreach (var property in await db.Properties.IgnoreQueryFilters().Where(p => p.OrgId == world.OrgId).ToListAsync())
                property.IsActive = false;
            await db.SaveChangesAsync();

            var keys = await Service(db, clock).EnsureAsync(world.OrgId, CancellationToken.None);

            Assert.DoesNotContain(MarketingSystemSegments.PropertyKey(world.First), keys);
            var left = await db.GuestSegments.IgnoreQueryFilters().AsNoTracking().Where(s => s.OrgId == world.OrgId && s.SystemKey != null)
                .Select(s => s.SystemKey!).ToListAsync();
            Assert.Contains(MarketingSystemSegments.PropertyKey(world.First), left);
            Assert.DoesNotContain(MarketingSystemSegments.PropertyKey(world.Second), left);
        }
    }

    private static MarketingSystemSegmentService Service(AppDbContext db, TimeProvider clock) =>
        new(db, new ResxMarketingSegmentNames(), clock, NullLogger<MarketingSystemSegmentService>.Instance);

    private static bool MatchesInMemory(Condition condition, MarketingSegmentFacts facts) =>
        condition.Groups.All(group => group.Rules.Count == 0
            || (group.Operator == "OR"
                ? group.Rules.Any(rule => MarketingSegmentRules.Matches(rule, facts))
                : group.Rules.All(rule => MarketingSegmentRules.Matches(rule, facts))));

    // The reference reads every row into memory and applies the definitions: the stays and the stays to come of GuestMatchRules on the day in
    // Rome, the contacts but those of an erased guest, and the band of the spend among the people who spent anything.
    private static async Task<List<MarketingSegmentFacts>> FactsAsync(AppDbContext db, Guid orgId, TimeProvider clock)
    {
        var stayDay = clock.TodayInRome();
        var today = clock.GetUtcNow().UtcDateTime;
        var profiles = await db.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == orgId && p.MergedIntoProfileId == null).ToListAsync();
        var guests = await db.Guests.IgnoreQueryFilters().AsNoTracking().Where(g => g.OrgId == orgId).ToListAsync();
        var erased = guests.Where(g => g.DataAnonymizedDate != null || g.IsDeleted || g.ErasureRequested).Select(g => g.Id).ToHashSet();
        var bookings = await db.Bookings.IgnoreQueryFilters().AsNoTracking().Where(b => b.OrgId == orgId && b.Status != BookingStatus.Cancelled).ToListAsync();
        var contacts = await db.GuestContacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.OrgId == orgId && c.GuestCrmProfileId != null).ToListAsync();
        var peers = profiles.Where(p => p.TotalSpend > 0).Select(p => p.TotalSpend).ToList();
        return profiles.Select(profile =>
        {
            var own = guests.Where(g => g.GuestCrmProfileId == profile.Id).Select(g => g.Id).ToHashSet();
            var stays = bookings.Where(b => own.Contains(b.GuestId)).Select(b => new MarketingBookingFact(
                b.CheckInDate,
                b.Source,
                b.NumberOfAdults,
                b.NumberOfChildren,
                b.NumberOfGuests,
                GuestMatchRules.IsStay(b.Status, b.CheckOutDate, b.NoShowAt, stayDay),
                GuestMatchRules.IsUpcoming(b.Status, b.CheckOutDate, b.NoShowAt, stayDay))).ToList();
            var stage = MarketingGuestCategories.Loyalty(profile.TotalStays, profile.LastStayAt, stays.Any(b => b.IsUpcoming), today, 3, 24);
            return new MarketingSegmentFacts(profile, today, stage)
            {
                Bookings = stays,
                Contacts = contacts.Where(c => c.GuestCrmProfileId == profile.Id && (c.GuestId is not { } guest || !erased.Contains(guest))).ToList(),
                SpendBand = MarketingSpendBandLimits.BandOf(profile.TotalSpend, peers),
            };
        }).ToList();
    }

    private static ConditionRule Rule(string field, string op, params string[] args) => new() { FieldId = field, Operator = op, Value = args };

    private static Condition One(ConditionRule rule) =>
        new() { Version = "1", Groups = [new ConditionGroup { Operator = "AND", Rules = [rule] }] };

    private static IEnumerable<Condition> EdgeConditions(World world)
    {
        var sets = new (string Field, string[] Values)[]
        {
            ("tripType", [.. MarketingSegmentRules.TripTypes, "FAMILY", "Business", "bogus", ""]),
            ("bookingChannel", [.. Enum.GetNames<BookingSource>(), "ota", "OTA", "direct", "airbnb", "bogus"]),
            ("staySeason", [.. MarketingSegmentRules.Seasons, "SUMMER", "bogus"]),
            ("spendBand", [.. MarketingSegmentRules.SpendBands, "Upper", "bogus"]),
            ("profileOrigin", [.. MarketingSegmentRules.Origins, "welcomelead", "IMPORTED", "bogus"]),
            ("contactState", [.. MarketingSegmentRules.ContactStates, "AwaitingConfirmation", "bogus"]),
        };
        foreach (var (field, values) in sets)
        {
            foreach (var value in values)
            {
                yield return One(Rule(field, "in", value));
                yield return One(Rule(field, "notIn", value));
            }

            yield return One(Rule(field, "in", values.Take(2).ToArray()));
            yield return One(Rule(field, "notIn", values.Skip(1).Take(2).ToArray()));
        }

        foreach (var flag in new[] { "true", "false", "True", "maybe" })
            yield return One(new ConditionRule { FieldId = "upcomingStay", Operator = "is", Value = flag });
        yield return One(new ConditionRule { FieldId = "upcomingStay", Operator = "is", Value = true });
        yield return One(new ConditionRule { FieldId = "upcomingStay", Operator = "is", Value = false });

        foreach (var system in MarketingSystemSegments.For([world.First, world.Second]))
            yield return system.Condition;

        yield return new Condition
        {
            Version = "1",
            Groups =
            [
                new ConditionGroup { Operator = "OR", Rules = [Rule("tripType", "in", "family"), Rule("staySeason", "in", "summer")] },
                new ConditionGroup { Operator = "AND", Rules = [Rule("contactState", "notIn", "noEmail"), Rule("stage", "notIn", "lost")] },
            ],
        };
    }

    private static IEnumerable<Condition> RandomConditions(World world, int count)
    {
        var random = new Random(20261208);
        var pool = new (string Field, string[] Operators, object[] Args)[]
        {
            ("tripType", ["in", "notIn"], [new[] { "family" }, new[] { "couple", "group" }, new[] { "single" }, new[] { "business", "withPets" }]),
            ("bookingChannel", ["in", "notIn"], [new[] { "ota" }, new[] { "Direct" }, new[] { "Airbnb", "BookingCom" }]),
            ("staySeason", ["in", "notIn"], [new[] { "summer" }, new[] { "winter", "spring" }, new[] { "autumn" }]),
            ("spendBand", ["in", "notIn"], [new[] { "upper" }, new[] { "lower", "middle" }]),
            ("profileOrigin", ["in", "notIn"], [new[] { "booking" }, new[] { "imported" }, new[] { "welcomeLead" }]),
            ("contactState", ["in", "notIn"], [new[] { "reachable" }, new[] { "awaitingConfirmation", "noConsent" }, new[] { "otaOnly", "optedOut", "noEmail" }]),
            ("upcomingStay", ["is"], [true, false]),
            ("stage", ["in", "notIn"], [new[] { "first" }, new[] { "returning", "loyal" }, new[] { "lost", "upcoming" }]),
            ("totalStays", ["greaterThan", "lessThan"], [new[] { "0" }, new[] { "2" }]),
            ("propertyHistory", ["in", "notIn"], [new[] { world.First.ToString() }, new[] { world.Second.ToString() }]),
        };
        for (var i = 0; i < count; i++)
        {
            var groups = new List<ConditionGroup>();
            for (var g = random.Next(1, 3); g > 0; g--)
            {
                var rules = new List<ConditionRule>();
                for (var r = random.Next(1, 4); r > 0; r--)
                {
                    var (field, operators, args) = pool[random.Next(pool.Length)];
                    rules.Add(new ConditionRule { FieldId = field, Operator = operators[random.Next(operators.Length)], Value = args[random.Next(args.Length)] });
                }

                groups.Add(new ConditionGroup { Operator = random.Next(2) == 0 ? "AND" : "OR", Rules = rules });
            }

            yield return new Condition { Version = "1", Groups = groups };
        }
    }

    private async Task<World> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await using var db = _database!.CreateContext();
        var org = HostScopeScenario.NewOrg("Casa Gruppi", $"gruppi-{suffix}");
        org.DefaultLanguage = "it";
        var owner = HostScopeScenario.NewUser($"auth0|gruppi-{suffix}", org.Id, UserRole.PropertyOwner);
        db.Orgs.Add(org);
        db.Users.Add(owner);
        await db.SaveChangesAsync();
        var first = HostScopeScenario.NewProperty(org.Id, owner.Id, "Trullo");
        var second = HostScopeScenario.NewProperty(org.Id, owner.Id, "Casa Bianca");
        db.Properties.AddRange(first, second);
        await db.SaveChangesAsync();

        var parties = new (int Adults, int Children, int Guests)[] { (1, 0, 1), (2, 0, 2), (2, 1, 3), (4, 0, 4), (1, 0, 3), (0, 0, 0), (2, 2, 4) };
        var sources = Enum.GetValues<BookingSource>();
        var checkIns = new[] { -200, -100, -40, -10, 5, 60, -300, -2 };
        var statuses = new[] { BookingStatus.CheckedOut, BookingStatus.Confirmed, BookingStatus.Cancelled, BookingStatus.CheckedIn, BookingStatus.Pending, BookingStatus.Confirmed };
        var overrides = new[]
        {
            "{}",
            "",
            "{\"TripType\":[\"Business\"]}",
            "{\"TripType\":\"family\"}",
            "{\"TripType\":[\"couple\",\"withPets\"]}",
            "not json",
            "{\"TripType\":[]}",
            "{\"Interests\":[\"mare\"]}",
        };
        var spends = new[] { 0m, 120m, 300m, 300m, 950m, 2400m, 80m };
        var cappedProfile = Guid.Empty;

        for (var i = 0; i < 56; i++)
        {
            var profile = new GuestCrmProfile
            {
                OrgId = org.Id,
                CompositeKeyHash = Guid.NewGuid().ToString("N"),
                Country = "IT",
                Language = "it",
                TagsJson = "[]",
                MarketingCategoryOverridesJson = overrides[i % overrides.Length],
                PropertyIdsJson = JsonSerializer.Serialize(i % 2 == 0 ? new[] { first.Id } : new[] { second.Id }),
                TotalStays = i % 5,
                TotalSpend = spends[i % spends.Length],
                ImportedStays = i % 9 == 0 ? 1 : 0,
                FirstStayAt = Today.AddDays(-400 + i),
                LastStayAt = Today.AddDays(-(i * 13 % 900)),
                CreatedAt = Today.AddDays(-5),
                UpdatedAt = Today.AddDays(-5),
            };
            db.GuestCrmProfiles.Add(profile);
            if (i == 0)
                cappedProfile = profile.Id;

            if (i % 4 != 3)
            {
                var guest = CrmTestWorld.AddGuest(db, org.Id, $"Ospite{i}", "Prova", $"ospite{i}@casazen-ospiti.it");
                guest.GuestCrmProfileId = profile.Id;
                if (i % 17 == 5)
                    guest.ErasureRequested = true;
                for (var b = 0; b < 1 + i % 3; b++)
                {
                    var k = i + b * 5;
                    var booking = CrmTestWorld.AddBooking(
                        db, guest, k % 2 == 0 ? first.Id : second.Id, statuses[k % statuses.Length], sources[k % sources.Length], checkIns[k % checkIns.Length], 3, 200m);
                    var party = parties[k % parties.Length];
                    booking.NumberOfAdults = party.Adults;
                    booking.NumberOfChildren = party.Children;
                    booking.NumberOfGuests = party.Guests;
                    if (k % 11 == 1 && booking.Status == BookingStatus.Confirmed)
                        booking.NoShowAt = Today.AddDays(-1);
                }

                if (i % 17 == 5)
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"cancellato{i}@casazen-ospiti.it", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, guestId: guest.Id));
            }

            switch (i % 10)
            {
                case 0:
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"confermato{i}@casazen-ospiti.it", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed));
                    break;
                case 1:
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"attesa{i}@casazen-ospiti.it", GuestContactOrigin.DirectBooking,
                        GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Pending));
                    break;
                case 2:
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"servizio{i}@casazen-ospiti.it", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed));
                    break;
                case 3:
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"ota{i}@guest.airbnb.com", GuestContactOrigin.OtaForward,
                        GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed));
                    break;
                case 4:
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"disiscritto{i}@casazen-ospiti.it", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, suppressed: true));
                    break;
                case 5:
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"demo{i}@example.com", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed));
                    break;
                case 6:
                    var imported = Contact(org.Id, profile.Id, $"lista{i}@casazen-ospiti.it", GuestContactOrigin.Imported,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed);
                    imported.ConsentSource = GuestConsentSource.HistoricalImport;
                    db.GuestContacts.Add(imported);
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"ota{i}@guest.booking.com", GuestContactOrigin.OtaForward,
                        GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed));
                    break;
                case 7:
                    var lead = Contact(org.Id, profile.Id, $"benvenuto{i}@casazen-ospiti.it", GuestContactOrigin.WelcomePage,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed);
                    lead.ConsentSource = GuestConsentSource.WelcomePage;
                    db.GuestContacts.Add(lead);
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"+39 333 000 00{i:00}", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, GuestContactChannel.Phone));
                    break;
                case 8:
                    db.GuestContacts.Add(Contact(org.Id, profile.Id, $"rimbalzo{i}@casazen-ospiti.it", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, suppressed: true, source: CrmContactRules.SuppressionSourceBounce));
                    var listed = Contact(org.Id, profile.Id, $"lista-nera{i}@casazen-ospiti.it", GuestContactOrigin.CheckIn,
                        GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed);
                    db.GuestContacts.Add(listed);
                    db.SuppressionListEntries.Add(new SuppressionListEntry { OrgId = org.Id, EmailHash = listed.ValueHash, Source = "unsubscribe", AddedAt = Today });
                    break;
            }
        }

        await db.SaveChangesAsync();

        var month = Now.Year * 100 + Now.Month;
        db.CampaignDeliveries.AddRange(Enumerable.Range(1, 2).Select(slot => new CampaignDelivery
        {
            OrgId = org.Id,
            CampaignId = Guid.NewGuid(),
            ProfileId = cappedProfile,
            ContactId = Guid.NewGuid(),
            Month = month,
            Slot = slot,
            CreatedAt = Today,
            Status = "Sent",
        }));
        await db.SaveChangesAsync();
        return new World(org.Id, first.Id, second.Id);
    }

    private static GuestContact Contact(
        Guid orgId,
        Guid profileId,
        string value,
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation,
        GuestContactChannel channel = GuestContactChannel.Email,
        bool suppressed = false,
        string? source = null,
        Guid? guestId = null)
    {
        var contact = CrmProfileApiWorld.NewContact(orgId, profileId, channel, value, origin, basis, confirmation, suppressed, guestId);
        contact.ValueHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("k:" + value))).ToLowerInvariant();
        contact.SuppressedSource = suppressed ? source ?? "unsubscribe" : null;
        if (confirmation == GuestContactConfirmation.Confirmed)
            contact.ConfirmedAt = Today.AddDays(-3);
        return contact;
    }
}
