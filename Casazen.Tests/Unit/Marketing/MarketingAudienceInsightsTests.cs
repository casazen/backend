using System.Globalization;
using System.Resources;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Resources;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingAudienceInsightsTests
{
    private static readonly ConditionEvaluator Evaluator = new(NullLogger<ConditionEvaluator>.Instance);

    [Theory]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, false, false, false, "reachable")]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, false, true, false, "test_address")]
    [InlineData(GuestContactOrigin.OtaForward, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed, false, true, false, "test_address")]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, false, false, true, "suppressed")]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, false, false, false, "reachable")]
    [InlineData(GuestContactOrigin.WelcomePage, GuestContactLegalBasis.Consent, GuestContactConfirmation.Pending, false, false, false, "not_confirmed")]
    [InlineData(GuestContactOrigin.Imported, GuestContactLegalBasis.Consent, GuestContactConfirmation.Unconfirmed, false, false, false, "not_confirmed")]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed, false, false, false, "no_basis")]
    [InlineData(GuestContactOrigin.OtaForward, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, false, false, false, "ota_forward")]
    [InlineData(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, true, false, false, "suppressed")]
    public void AudienceReasonOf_GivesTheReasonOfOneAddress_TheTestDomainFirst(
        GuestContactOrigin origin, GuestContactLegalBasis basis, GuestContactConfirmation confirmation, bool suppressed, bool neverDelivered, bool listed, string expected)
    {
        var contact = new GuestContact { Channel = GuestContactChannel.Email, Origin = origin, LegalBasis = basis, Confirmation = confirmation, IsSuppressed = suppressed };

        Assert.Equal(expected, CrmReachability.StayTied.AudienceReasonOf(contact, neverDelivered, listed));
    }

    [Fact]
    public void AudienceReasonOf_ABouncedAddress_IsUndeliverableNotAnOptOut()
    {
        var contact = new GuestContact
        {
            Channel = GuestContactChannel.Email,
            Origin = GuestContactOrigin.CheckIn,
            LegalBasis = GuestContactLegalBasis.Consent,
            Confirmation = GuestContactConfirmation.Confirmed,
            IsSuppressed = true,
            SuppressedSource = CrmContactRules.SuppressionSourceBounce,
        };

        Assert.Equal(CrmContactRules.ReasonUndeliverable, CrmReachability.StayTied.AudienceReasonOf(contact, false, true));
    }

    [Fact]
    public void BestAudienceReason_TakesTheBestAddressAndNoAddressIsNoEmail()
    {
        Assert.Equal(CrmContactRules.ReasonNoEmail, CrmContactRules.BestAudienceReason([]));
        Assert.Equal(CrmContactRules.ReasonNotConfirmed, CrmContactRules.BestAudienceReason(["ota_forward", "not_confirmed", "suppressed"]));
        Assert.Equal(CrmContactRules.ReasonReachable, CrmContactRules.BestAudienceReason(["test_address", "reachable"]));
        Assert.Equal(CrmContactRules.ReasonNoEmail, CrmContactRules.BestAudienceReason(["unknown"]));
        Assert.Equal(CrmContactRules.AudienceReasons.Count, CrmContactRules.AudienceReasons.Distinct().Count());
    }

    [Fact]
    public void SpendBandLimits_AreTheRanksOfTheDefinition_ForAnyListOfSpends()
    {
        var random = new Random(20261208);
        for (var round = 0; round < 500; round++)
        {
            var peers = Enumerable.Range(0, random.Next(0, 14)).Select(_ => (decimal)random.Next(1, 8) * 50).ToList();
            var limits = MarketingSpendBandLimits.Of(peers.Order().ToList());
            foreach (var spend in peers.Append(10m).Append(5000m).Append(0m))
            {
                var expected = MarketingSpendBandLimits.BandOf(spend, peers);
                var actual = limits is null || spend <= 0 ? null
                    : spend <= limits.LowerMax ? "lower"
                    : spend <= limits.MiddleMax ? "middle"
                    : "upper";
                Assert.True(expected == actual, $"{string.Join(",", peers)} / {spend}: {expected} vs {actual}");
            }
        }
    }

    [Theory]
    [InlineData(1, 0, 1, "single")]
    [InlineData(2, 0, 2, "couple")]
    [InlineData(2, 1, 3, "family")]
    [InlineData(4, 0, 4, "group")]
    [InlineData(1, 0, 3, "group")]
    [InlineData(0, 0, 0, "single")]
    public void TripOf_ReadsThePartyOfAStay(int adults, int children, int guests, string expected) =>
        Assert.Equal(expected, MarketingSegmentRules.TripOf(adults, children, guests));

    [Fact]
    public void TripTypesOf_TheChoiceOfTheHostReplacesThePartiesOfTheStays()
    {
        var stays = new[] { new MarketingBookingFact(new DateTime(2026, 7, 1), BookingSource.Direct, 2, 1, 3, true, false) };
        var derived = new MarketingSegmentFacts(new GuestCrmProfile { MarketingCategoryOverridesJson = "{}" }, DateTime.UtcNow, "first") { Bookings = stays };
        var chosen = derived with { Profile = new GuestCrmProfile { MarketingCategoryOverridesJson = "{\"TripType\":[\"business\"]}" } };
        var notAList = derived with { Profile = new GuestCrmProfile { MarketingCategoryOverridesJson = "{\"TripType\":\"business\"}" } };

        Assert.Equal(["family"], MarketingSegmentRules.TripTypesOf(derived));
        Assert.Equal(["business"], MarketingSegmentRules.TripTypesOf(chosen));
        Assert.Equal(["family"], MarketingSegmentRules.TripTypesOf(notAList));
    }

    [Fact]
    public void ContactStateOf_IsTheBestStateOfTheAddresses()
    {
        GuestContact Email(GuestContactOrigin origin, GuestContactLegalBasis basis, GuestContactConfirmation confirmation, bool suppressed = false) =>
            new() { Channel = GuestContactChannel.Email, Origin = origin, LegalBasis = basis, Confirmation = confirmation, IsSuppressed = suppressed };

        var ota = Email(GuestContactOrigin.OtaForward, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed);
        var waiting = Email(GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Pending);
        var customer = Email(GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed);
        var service = Email(GuestContactOrigin.CheckIn, GuestContactLegalBasis.ServiceOnly, GuestContactConfirmation.Unconfirmed);
        var confirmed = Email(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed);
        var optedOut = Email(GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, suppressed: true);

        var on = CrmReachability.StayTied;
        Assert.Equal("noEmail", MarketingSegmentRules.ContactStateOf([], on));
        Assert.Equal("otaOnly", MarketingSegmentRules.ContactStateOf([ota, optedOut], on));
        Assert.Equal("noConsent", MarketingSegmentRules.ContactStateOf([ota, service], on));
        Assert.Equal("awaitingConfirmation", MarketingSegmentRules.ContactStateOf([service, waiting, ota], on));
        Assert.Equal("reachable", MarketingSegmentRules.ContactStateOf([waiting, confirmed], on));
        Assert.Equal("reachable", MarketingSegmentRules.ContactStateOf([waiting, customer], on));
        Assert.Equal("optedOut", MarketingSegmentRules.ContactStateOf([optedOut], on));

        var off = CrmReachability.DoubleOptIn;
        Assert.Equal("reachable", MarketingSegmentRules.ContactStateOf([waiting, confirmed], off));
        Assert.Equal("awaitingConfirmation", MarketingSegmentRules.ContactStateOf([waiting, customer], off));
        Assert.Equal("awaitingConfirmation", MarketingSegmentRules.ContactStateOf([customer], off));
    }

    [Fact]
    public void FieldsFor_LeavesOutTheInsightFieldsWhileTheFlagIsOff()
    {
        var off = MarketingSegmentRules.FieldsFor(false).Select(field => field.FieldId).ToList();
        var on = MarketingSegmentRules.FieldsFor(true).Select(field => field.FieldId).ToList();

        Assert.DoesNotContain(off, MarketingSegmentRules.InsightFieldIds.Contains);
        Assert.All(MarketingSegmentRules.InsightFieldIds, id => Assert.Contains(id, on));
        Assert.True(MarketingSegmentRules.UsesInsightFields(MarketingSystemSegments.Find("families")!.Condition));
        Assert.False(MarketingSegmentRules.UsesInsightFields(MarketingSystemSegments.Find("recent60")!.Condition));
    }

    [Fact]
    public void SystemGroups_HaveTheAgreedKeysValidRulesAndAThemeEach()
    {
        string[] keys =
        [
            "recent60", "upcoming", "firstTime", "returning", "loyal", "lost", "families", "couples", "groups", "solo", "business", "withPets",
            "highSpend", "directBookers", "otaBookers", "summerGuests", "winterGuests", "imported", "welcomeLeads", "awaitingConfirmation",
        ];
        Assert.Equal(keys, MarketingSystemSegments.Fixed.Select(segment => segment.Key));
        Assert.All(MarketingSystemSegments.Fixed, segment =>
        {
            Assert.True(MarketingSegmentRules.IsValid(segment.Condition, Evaluator), segment.Key);
            Assert.Contains(segment.Theme, MarketingSystemSegments.Themes);
            Assert.All(segment.Condition.Groups.SelectMany(group => group.Rules), rule => Assert.NotNull(MarketingSegmentRules.TryParse(rule)));
            Assert.Same(segment, MarketingSystemSegments.Find(segment.Key));
        });

        var home = Guid.NewGuid();
        var property = MarketingSystemSegments.Find(MarketingSystemSegments.PropertyKey(home));
        Assert.NotNull(property);
        Assert.Equal(home, property.PropertyId);
        Assert.Equal(MarketingSystemSegments.ThemeHomes, property.Theme);
        Assert.Equal([home.ToString("D")], MarketingSegmentRules.PropertyReferences(property.Condition));
        Assert.True(MarketingSegmentRules.IsValid(property.Condition, Evaluator));
        Assert.Null(MarketingSystemSegments.Find("property-junk"));
        Assert.Null(MarketingSystemSegments.Find(null));
        Assert.Equal(keys.Length + 1, MarketingSystemSegments.For([home, home]).Count);
    }

    [Fact]
    public void SystemGroupNames_ExistInItalianAndEnglish_AndAreNeverTheKey()
    {
        var names = new ResxMarketingSegmentNames();
        foreach (var segment in MarketingSystemSegments.Fixed)
        {
            var italian = names.Name(segment.Key, null, "it");
            var english = names.Name(segment.Key, null, "en");
            Assert.NotEqual(segment.Key, italian);
            Assert.NotEqual(segment.Key, english);
            Assert.NotEqual(italian, english);
            Assert.True(italian.Length <= GuestSegment.NameMaxLength);
        }

        var key = MarketingSystemSegments.PropertyKey(Guid.NewGuid());
        Assert.Equal("Ospiti di Trullo", names.Name(key, " Trullo ", "it"));
        Assert.Equal("Guests of Trullo", names.Name(key, "Trullo", "EN"));
        Assert.Equal("Ospiti degli ultimi 60 giorni", names.Name("recent60", null, "de"));

        var manager = new ResourceManager(typeof(SharedResources).FullName!, typeof(SharedResources).Assembly);
        foreach (var culture in new[] { CultureInfo.GetCultureInfo("it"), CultureInfo.GetCultureInfo("en") })
            Assert.False(string.IsNullOrWhiteSpace(manager.GetString("segment_system_readonly", culture)));
    }

    [Fact]
    public void ReaderName_NamesAFixedSystemGroupInTheReadersLanguage_AndKeepsTheOthersAsStored()
    {
        var names = new ResxMarketingSegmentNames();
        var recent = new GuestSegment { Name = "Ospiti degli ultimi 60 giorni", SystemKey = "recent60" };
        var home = new GuestSegment { Name = "Ospiti di Trullo", SystemKey = MarketingSystemSegments.PropertyKey(Guid.NewGuid()) };
        var own = new GuestSegment { Name = "I miei ospiti" };

        Assert.Equal(names.Name("recent60", null, "en"), MarketingSystemSegments.ReaderName(recent, names, "en"));
        Assert.Equal("Ospiti di Trullo", MarketingSystemSegments.ReaderName(home, names, "en"));
        Assert.Equal("I miei ospiti", MarketingSystemSegments.ReaderName(own, names, "en"));
        Assert.Equal(recent.Name, MarketingSystemSegments.ReaderName(recent, null, "en"));
    }

    [Fact]
    public void ConsentCollectionActive_NeedsBothVersionsOfTheTexts()
    {
        Assert.False(MarketingAudienceReasonBreakdown.ConsentCollectionActive(new Core.Options.GdprOptions()));
        Assert.False(MarketingAudienceReasonBreakdown.ConsentCollectionActive(new Core.Options.GdprOptions { MarketingConsentVersion = "2026-01" }));
        Assert.True(MarketingAudienceReasonBreakdown.ConsentCollectionActive(
            new Core.Options.GdprOptions { MarketingConsentVersion = "2026-01", SoftOptInNoticeVersion = "2026-01" }));
    }

    [Fact]
    public void Matches_UpcomingStayAndChannel_ReadTheBookingsOfThePerson()
    {
        var facts = new MarketingSegmentFacts(new GuestCrmProfile(), DateTime.UtcNow, "first")
        {
            Bookings =
            [
                new MarketingBookingFact(new DateTime(2026, 1, 10), BookingSource.Airbnb, 2, 0, 2, true, false),
                new MarketingBookingFact(new DateTime(2026, 12, 20), BookingSource.Direct, 2, 0, 2, false, true),
            ],
        };

        Assert.True(MarketingSegmentRules.Matches(new ConditionRule { FieldId = "upcomingStay", Operator = "is", Value = true }, facts));
        Assert.False(MarketingSegmentRules.Matches(new ConditionRule { FieldId = "upcomingStay", Operator = "is", Value = false }, facts));
        Assert.True(MarketingSegmentRules.Matches(new ConditionRule { FieldId = "bookingChannel", Operator = "in", Value = new[] { "ota" } }, facts));
        Assert.False(MarketingSegmentRules.Matches(new ConditionRule { FieldId = "bookingChannel", Operator = "notIn", Value = new[] { "direct" } }, facts));
        Assert.True(MarketingSegmentRules.Matches(new ConditionRule { FieldId = "staySeason", Operator = "in", Value = new[] { "winter" } }, facts));
        Assert.False(MarketingSegmentRules.Matches(new ConditionRule { FieldId = "upcomingStay", Operator = "is", Value = "maybe" }, facts));
    }
}
