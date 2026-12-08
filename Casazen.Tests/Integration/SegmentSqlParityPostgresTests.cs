using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Casazen.Tests.Unit;
using Xunit;

namespace Casazen.Tests.Integration;

/// <summary>
/// The audience of a group chosen by PostgreSQL (<see cref="MarketingAudienceQuery"/>) is the audience the rules choose in memory
/// (<see cref="MarketingSegmentRules.Matches"/>, the reference): every field and operator with its edges (case and accents, quotes in a tag, an
/// interest only suggested or dismissed, the spellings of a property id, the day of the loyalty cutoff, arguments that do not parse, empty
/// groups, AND and OR), a fixed set of random conditions, and the recipients, one per person, with the keyed and the old suppression and the
/// monthly limit.
/// </summary>
public class SegmentSqlParityPostgresTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 8, 0, 0, TimeSpan.Zero);

    private static readonly DateTime Today = new(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc);

    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateMigratedAsync("segsql");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private sealed record World(Guid OrgId, Guid First, Guid Second, Dictionary<Guid, bool> Upcoming);

    [PostgresFact]
    public async Task SegmentSql_EdgesAndRandomConditions_CountWhatTheRulesInMemoryCount_Test()
    {
        var world = await SeedAsync();
        var clock = new FakeTimeProvider(Now);
        await using var db = _database!.CreateContext();
        var query = new MarketingAudienceQuery(db, clock);
        var profiles = await db.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == world.OrgId && p.MergedIntoProfileId == null).ToListAsync();
        var scope = new HostScope(world.OrgId);

        var conditions = EdgeConditions(world).Concat(RandomConditions(world, 300)).ToList();
        foreach (var condition in conditions)
        {
            var expected = profiles.Count(p => MatchesInMemory(condition, p, world, Now.UtcDateTime));
            var counts = await query.CountAsync(condition, scope, null, CancellationToken.None);
            Assert.True(expected == counts.Matching, $"{JsonSerializer.Serialize(condition)}: memory {expected}, SQL {counts.Matching}");
        }
    }

    [PostgresFact]
    public async Task SegmentSql_Recipients_OnePerPerson_SuppressionAndMonthlyLimit_AsTheReference_Test()
    {
        var world = await SeedAsync();
        var clock = new FakeTimeProvider(Now);
        var all = new Condition { Version = "1", Groups = [] };
        await using var db = _database!.CreateContext();
        var query = new MarketingAudienceQuery(db, clock);
        var scope = new HostScope(world.OrgId);

        var recipients = await query.RecipientsAsync(all, scope, null, applyMonthlyCap: false, CancellationToken.None);
        var capped = await query.RecipientsAsync(all, scope, null, applyMonthlyCap: true, CancellationToken.None);
        var counts = await query.CountAsync(all, scope, null, CancellationToken.None);
        var onlyFirstHouse = await query.CountAsync(all, scope, world.First, CancellationToken.None);

        var byProfile = recipients.ToDictionary(r => r.GuestCrmProfileId!.Value, r => r.Value);
        Assert.Equal(recipients.Count, byProfile.Count);
        Assert.Equal("anna.recente@casazen-ospiti.it", byProfile[ProfileOf(db, "anna.recente@casazen-ospiti.it")]);
        Assert.Equal("bruno.mai@casazen-ospiti.it", byProfile[ProfileOf(db, "bruno.mai@casazen-ospiti.it")]);
        Assert.Equal("carla.vecchia@casazen-ospiti.it", byProfile[ProfileOf(db, "carla.vecchia@casazen-ospiti.it")]);
        Assert.DoesNotContain(recipients, r => r.Value is "carla.chiave@casazen-ospiti.it" or "carla.legacy@casazen-ospiti.it" or "dario@casazen-ospiti.it");
        Assert.Equal(3, recipients.Count);
        Assert.Equal(2, capped.Count);
        Assert.DoesNotContain(capped, r => r.Value == "bruno.mai@casazen-ospiti.it");
        Assert.Equal(new MarketingAudienceQuery.Counts(2, 3, counts.Matching), counts);
        Assert.True(onlyFirstHouse.Matching < counts.Matching);
    }

    [PostgresFact]
    public async Task SegmentSql_PropertyScopedAudience_UsesOnlyContactsGivenAtThatProperty_Test()
    {
        var world = await SeedAsync();
        var clock = new FakeTimeProvider(Now);
        var all = new Condition { Version = "1", Groups = [] };
        var firstAddress = $"scope-first-{Guid.NewGuid():N}@casazen-ospiti.it";
        var secondAddress = $"scope-second-{Guid.NewGuid():N}@casazen-ospiti.it";

        await using (var seed = _database!.CreateContext())
        {
            var profile = new GuestCrmProfile
            {
                OrgId = world.OrgId,
                CompositeKeyHash = Guid.NewGuid().ToString("N"),
                Country = "IT",
                Language = "it",
                PropertyIdsJson = JsonSerializer.Serialize(new[] { world.First, world.Second }.Order()),
                TagsJson = "[]",
                TotalStays = 2,
                TotalSpend = 200m,
                FirstStayAt = Today.AddDays(-20),
                LastStayAt = Today.AddDays(-10),
                CreatedAt = Today.AddDays(-30),
                UpdatedAt = Today.AddDays(-30),
            };
            seed.GuestCrmProfiles.Add(profile);
            var firstContact = Email(seed, profile, firstAddress, world.First, Today.AddDays(-3));
            _ = Email(seed, profile, secondAddress, world.Second, Today.AddDays(-1));
            await seed.SaveChangesAsync();

            Assert.Equal(world.First, await seed.GuestContactSources
                .Where(source => source.GuestContactId == firstContact.Id)
                .Select(source => source.PropertyId!.Value)
                .SingleAsync());
        }

        await using var db = _database!.CreateContext();
        var query = new MarketingAudienceQuery(db, clock);

        var firstHouseRecipients = await query.RecipientsAsync(all, new HostScope(world.OrgId), world.First, applyMonthlyCap: false, CancellationToken.None);
        var firstHouseCounts = await query.CountAsync(all, new HostScope(world.OrgId), world.First, CancellationToken.None);
        var secondHouseRecipients = await query.RecipientsAsync(all, new HostScope(world.OrgId), world.Second, applyMonthlyCap: false, CancellationToken.None);

        Assert.Contains(firstHouseRecipients, contact => contact.Value == firstAddress);
        Assert.DoesNotContain(firstHouseRecipients, contact => contact.Value == secondAddress);
        Assert.Contains(secondHouseRecipients, contact => contact.Value == secondAddress);
        Assert.Equal(1, firstHouseCounts.Eligible);
        Assert.Equal(1, firstHouseCounts.Reachable);

        static GuestContact Email(AppDbContext db, GuestCrmProfile profile, string value, Guid propertyId, DateTime confirmedAt)
        {
            var contact = CrmProfileApiWorld.NewContact(
                profile.OrgId,
                profile.Id,
                GuestContactChannel.Email,
                value,
                GuestContactOrigin.Imported,
                GuestContactLegalBasis.Consent,
                GuestContactConfirmation.Confirmed);
            contact.ValueHash = Hash(value);
            contact.ConfirmedAt = confirmedAt;
            db.GuestContacts.Add(contact);
            db.GuestContactSources.Add(new GuestContactSource
            {
                OrgId = profile.OrgId,
                GuestContactId = contact.Id,
                PropertyId = propertyId,
                CreatedAt = confirmedAt,
            });
            return contact;
        }
    }

    private static Guid ProfileOf(AppDbContext db, string email) =>
        db.GuestContacts.AsNoTracking().IgnoreQueryFilters().Where(c => c.ValueHash == Hash(email)).Select(c => c.GuestCrmProfileId!.Value).Single();

    private static string Hash(string email) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("k:" + email))).ToLowerInvariant();

    private static bool MatchesInMemory(Condition condition, GuestCrmProfile profile, World world, DateTime today)
    {
        var stage = MarketingGuestCategories.Loyalty(profile.TotalStays, profile.LastStayAt, world.Upcoming.GetValueOrDefault(profile.Id), today, 3, 24);
        return condition.Groups.All(group => group.Rules.Count == 0
            || (group.Operator == "OR"
                ? group.Rules.Any(rule => MarketingSegmentRules.Matches(rule, profile, today, stage))
                : group.Rules.All(rule => MarketingSegmentRules.Matches(rule, profile, today, stage))));
    }

    private static Condition One(string field, string op, params string[] args) =>
        new() { Version = "1", Groups = [new ConditionGroup { Operator = "AND", Rules = [new ConditionRule { FieldId = field, Operator = op, Value = args }] }] };

    private static IEnumerable<Condition> EdgeConditions(World world)
    {
        var cutoff = Today.AddMonths(-24);
        yield return new Condition { Version = "1", Groups = [] };
        yield return new Condition { Version = "1", Groups = [new ConditionGroup { Operator = "OR", Rules = [] }] };
        foreach (var country in new[] { "it", "IT", "österreich", "ÖSTERREICH", "", "de" })
        {
            yield return One("country", "in", country);
            yield return One("country", "notIn", country);
        }

        yield return One("language", "in", "EN", "de");
        foreach (var tag in new[] { "mare", "CAFFÈ", "it's", "back\\slash", "music", "cinema", "nature", "vino", " vino", "" })
        {
            yield return One("tag", "in", tag);
            yield return One("tag", "notIn", tag);
        }

        foreach (var id in new[] { world.First.ToString(), world.First.ToString().ToUpperInvariant(), world.First.ToString("B"), world.First.ToString("N"), "junk" })
        {
            yield return One("propertyHistory", "in", id);
            yield return One("propertyHistory", "notIn", id);
        }

        foreach (var stage in new[] { "upcoming", "noStay", "LOST", "loyal", "returning", "first", "bogus" })
        {
            yield return One("stage", "in", stage);
            yield return One("stage", "notIn", stage);
        }

        foreach (var field in new[] { "totalStays", "totalSpend" })
        {
            yield return One(field, "equals", "2");
            yield return One(field, "greaterThan", "99.5");
            yield return One(field, "lessThan", "1");
            yield return One(field, "between", "1", "3");
            yield return One(field, "between", "1");
            yield return One(field, "between", "1", "2", "3");
            yield return One(field, "equals", "abc");
        }

        foreach (var field in new[] { "firstStayAt", "lastStayAt" })
        {
            yield return One(field, "inLast", "60");
            yield return One(field, "inLast", "0");
            yield return One(field, "inLast", "-1");
            yield return One(field, "inLast", "36501");
            yield return One(field, "before", cutoff.ToString("O"));
            yield return One(field, "after", cutoff.ToString("yyyy-MM-dd"));
            yield return One(field, "between", cutoff.AddDays(-1).ToString("O"), cutoff.ToString("O"));
            yield return One(field, "before", "domani");
        }

        yield return new Condition
        {
            Version = "1",
            Groups =
            [
                new ConditionGroup { Operator = "OR", Rules = [Rule("tag", "in", "mare"), Rule("stage", "in", "upcoming")] },
                new ConditionGroup { Operator = "AND", Rules = [Rule("country", "notIn", "de"), Rule("totalStays", "lessThan", "4")] },
            ],
        };
    }

    private static ConditionRule Rule(string field, string op, params string[] args) => new() { FieldId = field, Operator = op, Value = args };

    private static IEnumerable<Condition> RandomConditions(World world, int count)
    {
        var random = new Random(20261205);
        var pool = new (string Field, string[] Operators, string[][] Args)[]
        {
            ("country", ["in", "notIn"], [["it"], ["Österreich", "de"], [""]]),
            ("language", ["in", "notIn"], [["it"], ["EN"]]),
            ("tag", ["in", "notIn"], [["mare"], ["music", "vino"], ["cinema"], ["caffè"]]),
            ("stage", ["in", "notIn"], [["upcoming"], ["noStay", "first"], ["lost", "loyal"], ["returning"]]),
            ("propertyHistory", ["in", "notIn"], [[world.First.ToString()], [world.Second.ToString(), "junk"]]),
            ("totalStays", ["equals", "greaterThan", "lessThan", "between"], [["0"], ["2"], ["1", "3"], ["x"]]),
            ("totalSpend", ["equals", "greaterThan", "lessThan", "between"], [["100"], ["99.5"], ["0", "1000"]]),
            ("lastStayAt", ["before", "after", "between", "inLast"], [["30"], ["2025-01-01"], ["2024-11-01", "2026-11-06"], ["400"]]),
            ("firstStayAt", ["before", "after", "between", "inLast"], [["2026-01-01"], ["365"], ["2020-01-01", "2026-01-01"]]),
        };
        for (var i = 0; i < count; i++)
        {
            var groups = new List<ConditionGroup>();
            for (var g = random.Next(1, 4); g > 0; g--)
            {
                var rules = new List<ConditionRule>();
                for (var r = random.Next(0, 4); r > 0; r--)
                {
                    var (field, operators, args) = pool[random.Next(pool.Length)];
                    rules.Add(Rule(field, operators[random.Next(operators.Length)], args[random.Next(args.Length)]));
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
        var org = HostScopeScenario.NewOrg("Casa Segmenti", $"segmenti-{suffix}");
        var owner = HostScopeScenario.NewUser($"auth0|segmenti-{suffix}", org.Id, UserRole.PropertyOwner);
        db.Orgs.Add(org);
        db.Users.Add(owner);
        await db.SaveChangesAsync();
        var first = HostScopeScenario.NewProperty(org.Id, owner.Id, "Trullo");
        var second = HostScopeScenario.NewProperty(org.Id, owner.Id, "Casa Bianca");
        db.Properties.AddRange(first, second);
        await db.SaveChangesAsync();

        var today = Today;
        var cutoff = today.AddMonths(-24);
        var countries = new[] { "IT", "it", "Österreich", "ÖSTERREICH", "", "DE" };
        var languages = new[] { "it", "EN", "de" };
        var tags = new[] { "[]", "", "[\"Mare\"]", "[\"caffè\",\"it's\"]", "[\"back\\\\slash\"]", " [\"Vino\"] ", "not json", "[\" vino \"]" };
        var overrides = new[]
        {
            "{}",
            "",
            JsonSerializer.Serialize(new MarketingCategoryChoices { Interests = ["music"], SuggestedInterests = ["cinema"], DismissedInterests = ["nature"] }),
            JsonSerializer.Serialize(new MarketingCategoryChoices { Interests = ["MARE"] }),
        };
        var properties = new[]
        {
            "[]",
            JsonSerializer.Serialize(new[] { first.Id }),
            JsonSerializer.Serialize(new[] { first.Id, second.Id }.Order()),
            JsonSerializer.Serialize(new[] { second.Id }),
        };
        var lastStays = new[] { today.AddDays(-10), cutoff, cutoff.AddDays(1), cutoff.AddDays(-1).AddHours(23), today.AddDays(-400), today };
        var spends = new[] { 0m, 99.5m, 100m, 1000m };
        var upcoming = new Dictionary<Guid, bool>();

        for (var i = 0; i < 48; i++)
        {
            var stays = i % 6;
            var last = lastStays[i % lastStays.Length];
            var profile = new GuestCrmProfile
            {
                OrgId = org.Id,
                CompositeKeyHash = Guid.NewGuid().ToString("N"),
                Country = countries[i % countries.Length],
                Language = languages[i % languages.Length],
                TagsJson = tags[i % tags.Length],
                MarketingCategoryOverridesJson = overrides[i % overrides.Length],
                PropertyIdsJson = properties[i % properties.Length],
                TotalStays = stays,
                TotalSpend = spends[i % spends.Length],
                FirstStayAt = last.AddDays(-(i % 3) * 200),
                LastStayAt = last,
                CreatedAt = today.AddDays(-5),
                UpdatedAt = today.AddDays(-5),
            };
            db.GuestCrmProfiles.Add(profile);
            if (i % 4 == 0)
            {
                var guest = CrmTestWorld.AddGuest(db, org.Id, $"Ospite{i}", "Prova", $"ospite{i}@casazen-ospiti.it");
                guest.GuestCrmProfileId = profile.Id;
                var booking = CrmTestWorld.AddBooking(db, guest, first.Id, i % 8 == 0 ? BookingStatus.Confirmed : BookingStatus.CheckedIn, BookingSource.Direct, 5, 3, 300m);
                if (i % 16 == 0)
                    booking.NoShowAt = today;
                upcoming[profile.Id] = i % 16 != 0;
            }
        }

        var tomb = new GuestCrmProfile
        {
            OrgId = org.Id,
            CompositeKeyHash = Guid.NewGuid().ToString("N"),
            TagsJson = "[\"Mare\"]",
            PropertyIdsJson = "[]",
            Country = "IT",
            Language = "it",
            TotalStays = 2,
            LastStayAt = today.AddDays(-3),
            FirstStayAt = today.AddDays(-3),
        };
        db.GuestCrmProfiles.Add(tomb);
        await db.SaveChangesAsync();

        GuestCrmProfile Person(string name)
        {
            var profile = new GuestCrmProfile
            {
                OrgId = org.Id,
                CompositeKeyHash = Guid.NewGuid().ToString("N"),
                Country = "IT",
                Language = "it",
                TagsJson = "[]",
                PropertyIdsJson = JsonSerializer.Serialize(new[] { second.Id }),
                TotalStays = 1,
                FirstStayAt = today.AddDays(-30),
                LastStayAt = today.AddDays(-30),
            };
            db.GuestCrmProfiles.Add(profile);
            return profile;
        }

        void Email(GuestCrmProfile profile, string value, DateTime? confirmedAt, GuestContactOrigin origin = GuestContactOrigin.CheckIn)
        {
            var contact = CrmProfileApiWorld.NewContact(
                org.Id, profile.Id, GuestContactChannel.Email, value, origin, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed);
            contact.ValueHash = Hash(value);
            contact.ConfirmedAt = confirmedAt;
            db.GuestContacts.Add(contact);
        }

        var anna = Person("anna");
        Email(anna, "anna.vecchia@casazen-ospiti.it", today.AddDays(-50));
        Email(anna, "anna.recente@casazen-ospiti.it", today.AddDays(-5));
        var bruno = Person("bruno");
        Email(bruno, "bruno.data@casazen-ospiti.it", today.AddDays(-1));
        Email(bruno, "bruno.mai@casazen-ospiti.it", null);
        var carla = Person("carla");
        Email(carla, "carla.chiave@casazen-ospiti.it", today.AddDays(-1));
        Email(carla, "carla.legacy@casazen-ospiti.it", today.AddDays(-2));
        Email(carla, "carla.vecchia@casazen-ospiti.it", today.AddDays(-3));
        var dario = Person("dario");
        Email(dario, "dario@casazen-ospiti.it", today.AddDays(-1), GuestContactOrigin.OtaForward);
        var tombContact = CrmProfileApiWorld.NewContact(
            org.Id, tomb.Id, GuestContactChannel.Email, "tomba@casazen-ospiti.it", GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed);
        db.GuestContacts.Add(tombContact);
        await db.SaveChangesAsync();
        tomb.MergedIntoProfileId = anna.Id;

        db.SuppressionListEntries.Add(new SuppressionListEntry { OrgId = org.Id, EmailHash = Hash("carla.chiave@casazen-ospiti.it"), Source = "unsubscribe", AddedAt = today });
        db.SuppressionListEntries.Add(new SuppressionListEntry
        {
            OrgId = org.Id,
            EmailHash = SuppressionService.LegacyEmailHash("carla.legacy@casazen-ospiti.it"),
            Source = "unsubscribe",
            AddedAt = today.AddYears(-1),
        });
        var month = Now.Year * 100 + Now.Month;
        var campaign = new Campaign { OrgId = org.Id, Subject = "Prova", Body = "Prova", Status = CampaignStatus.Sent, CreatedAt = today };
        var segment = new GuestSegment { OrgId = org.Id, Name = "Tutti", ConditionJson = "{\"version\":\"1\",\"groups\":[]}", CreatedAt = today };
        db.GuestSegments.Add(segment);
        campaign.SegmentId = segment.Id;
        db.Campaigns.Add(campaign);
        await db.SaveChangesAsync();
        db.CampaignDeliveries.Add(new CampaignDelivery { CampaignId = campaign.Id, OrgId = org.Id, ProfileId = bruno.Id, Month = month, Slot = 1, CreatedAt = today, Status = "Sent" });
        var second2 = new Campaign { OrgId = org.Id, SegmentId = segment.Id, Subject = "Prova 2", Body = "Prova", Status = CampaignStatus.Sent, CreatedAt = today };
        db.Campaigns.Add(second2);
        await db.SaveChangesAsync();
        db.CampaignDeliveries.Add(new CampaignDelivery { CampaignId = second2.Id, OrgId = org.Id, ProfileId = bruno.Id, Month = month, Slot = 2, CreatedAt = today, Status = "Sent" });
        await db.SaveChangesAsync();

        return new World(org.Id, first.Id, second.Id, upcoming);
    }
}
