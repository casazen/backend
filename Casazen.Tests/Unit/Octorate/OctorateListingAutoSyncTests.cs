using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Octorate;
using Casazen.Infrastructure.Photos;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateListingAutoSyncTests
{
    private const string PublicBase = "https://storage.test/public/";
    private const string Accommodation = "432090";
    private const string Product = "970341";

    private static readonly Guid OrgId = Guid.Parse("5a1e2d3c-6b5a-4978-8a1b-2c3d4e5f6a42");
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly string _database = $"listing-auto-sync-{Guid.NewGuid():N}";
    private readonly Mock<IOctorateApiClient> _client = new();
    private readonly Mock<IContentPushService> _push = new(MockBehavior.Strict);
    private readonly Mock<IOutsideChangeService> _outside = new(MockBehavior.Strict);
    private readonly Mock<ICalendarChangeRecorder> _calendar = new();
    private readonly Mock<IBackgroundJobClient> _jobs = new();
    private readonly Mock<IFileStorage> _storage = new();
    private readonly List<CalendarWindow> _recorded = [];
    private OctorateDescriptions _held = new() { Description = new Dictionary<string, string> { ["IT"] = "Vista lago" } };

    public OctorateListingAutoSyncTests()
    {
        _storage
            .Setup(s => s.TryGetPublicKey(It.IsAny<string>()))
            .Returns<string>(url => url.StartsWith(PublicBase, StringComparison.Ordinal) ? url[PublicBase.Length..] : null);
        _client.Setup(c => c.GetPropertyAsync(Accommodation, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctorateProperty { Id = Accommodation, Name = "Florida" });
        _client.Setup(c => c.GetDescriptionsAsync(Accommodation, Product, It.IsAny<CancellationToken>())).ReturnsAsync(() => _held);
        _client.Setup(c => c.GetContentRoomsAsync(Accommodation, Product, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _client.Setup(c => c.UploadPhotoAsync(Accommodation, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctoratePhotoQueueEntry("q-1", OctoratePhotoQueueState.Waiting, null, null));
        _calendar
            .Setup(r => r.RecordAsync(It.IsAny<CalendarChangeKind>(), It.IsAny<IReadOnlyCollection<CalendarWindow>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<IReadOnlyDictionary<Guid, CalendarSendOutcome>?>()))
            .ReturnsAsync((CalendarChangeKind _, IReadOnlyCollection<CalendarWindow> windows, string? _, string? _, CancellationToken _, Guid? _,
                IReadOnlyDictionary<Guid, CalendarSendOutcome>? _) =>
            {
                _recorded.AddRange(windows);
                return new CalendarChangeRecord(new CalendarChangeProcess { OrgId = OrgId, State = CalendarChangeState.Queued }, []);
            });
    }

    [Fact]
    public async Task Sync_SendsTheContentAndThePhotosOnce_AndNothingWhileNothingChanged()
    {
        var propertyId = await SeedAsync(photos: 2);

        await RunAsync(propertyId);
        await RunAsync(propertyId);

        _client.Verify(c => c.UpdatePropertyAsync(Accommodation, It.IsAny<OctoratePropertyUpdate>(), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.UpdateDescriptionsAsync(Accommodation, Product, It.IsAny<OctorateDescriptions>(), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.UploadPhotoAsync(Accommodation, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        await using var db = NewDb();
        var mapping = await db.OctorateListingMappings.SingleAsync();
        Assert.NotNull(mapping.ContentSyncedHash);
        Assert.True(ListingChannelBaseline.Parse(mapping.OctorateContentHashesJson).HasBaseline);
    }

    [Fact]
    public async Task Sync_AGroupOctorateRefuses_IsSkipped_AndTheOthersThePhotosAndTheBaselineStillGo()
    {
        var propertyId = await SeedAsync(photos: 1);
        await using (var db = NewDb())
        {
            var property = await db.Properties.SingleAsync();
            property.CheckInFrom = new TimeOnly(15, 0);
            await db.SaveChangesAsync();
        }

        _client.Setup(c => c.UpdateReservationRulesAsync(Accommodation, Product, It.IsAny<OctorateReservationRules>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OctorateRequestRejectedException(400));

        await RunAsync(propertyId);
        await RunAsync(propertyId);

        _client.Verify(c => c.UpdateDescriptionsAsync(Accommodation, Product, It.IsAny<OctorateDescriptions>(), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.UploadPhotoAsync(Accommodation, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        await using var check = NewDb();
        var mapping = await check.OctorateListingMappings.SingleAsync();
        Assert.NotNull(mapping.ContentSyncedHash);
        Assert.True(ListingChannelBaseline.Parse(mapping.OctorateContentHashesJson).HasBaseline);
    }

    [Fact]
    public async Task Sync_AContentSendThatFails_DoesNotHoldBackThePrices()
    {
        var propertyId = await SeedAsync(photos: 0);
        _client.Setup(c => c.UpdatePropertyAsync(Accommodation, It.IsAny<OctoratePropertyUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Octorate unreachable"));

        await Assert.ThrowsAsync<HttpRequestException>(() => RunAsync(propertyId));

        Assert.Single(_recorded);
        await using var check = NewDb();
        var mapping = await check.OctorateListingMappings.SingleAsync();
        Assert.NotNull(mapping.RatesSyncedHash);
        Assert.Null(mapping.ContentSyncedHash);
    }

    [Fact]
    public async Task Sync_AChangeInCasaZen_IsSentAgain()
    {
        var propertyId = await SeedAsync(photos: 0);
        await RunAsync(propertyId);

        await using (var db = NewDb())
        {
            var property = await db.Properties.SingleAsync();
            property.Description = "Una casa nuova sul lago";
            await db.SaveChangesAsync();
        }

        await RunAsync(propertyId);

        _client.Verify(c => c.UpdateDescriptionsAsync(Accommodation, Product, It.IsAny<OctorateDescriptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Sync_TextsChangedOnOctorate_AreTakenIntoCasaZen_AndNotSentBack()
    {
        var propertyId = await SeedAsync(photos: 0);
        await RunAsync(propertyId);
        _held = new OctorateDescriptions { Description = new Dictionary<string, string> { ["IT"] = "Scritto su Octorate" } };
        _outside.Setup(o => o.AdoptDescriptionsAsync(OrgId, propertyId, _held, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await RunAsync(propertyId);
        await RunAsync(propertyId);

        _outside.Verify(o => o.AdoptDescriptionsAsync(OrgId, propertyId, _held, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.UpdateDescriptionsAsync(Accommodation, Product, It.IsAny<OctorateDescriptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sync_TextsChangedOnOctorate_ButNotTaken_DoNotAdvanceTheBaseline()
    {
        var propertyId = await SeedAsync(photos: 0);
        await RunAsync(propertyId);
        string? baseline;
        await using (var before = NewDb())
        {
            baseline = (await before.OctorateListingMappings.AsNoTracking().SingleAsync()).OctorateContentHashesJson;
        }
        _held = new OctorateDescriptions { Description = new Dictionary<string, string> { ["IT"] = "Un testo troppo lungo su Octorate" } };
        _outside.Setup(o => o.AdoptDescriptionsAsync(OrgId, propertyId, _held, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await RunAsync(propertyId);
        await RunAsync(propertyId);

        _outside.Verify(o => o.AdoptDescriptionsAsync(OrgId, propertyId, _held, It.IsAny<CancellationToken>()), Times.Exactly(2));
        await using var check = NewDb();
        Assert.Equal(baseline, (await check.OctorateListingMappings.AsNoTracking().SingleAsync()).OctorateContentHashesJson);
    }

    [Fact]
    public async Task Sync_TheCalendarOfTheLinkIsTheFirstSend_AndAChangedPriceRecordsACalendarChangeOverTheHorizon()
    {
        var propertyId = await SeedAsync(photos: 0, publishedAtLink: true);
        await RunAsync(propertyId);
        Assert.Empty(_recorded);

        await using (var db = NewDb())
        {
            var property = await db.Properties.SingleAsync();
            property.NightlyRate = 120m;
            await db.SaveChangesAsync();
        }

        await RunAsync(propertyId);
        await RunAsync(propertyId);

        var window = Assert.Single(_recorded);
        Assert.Equal((propertyId, new DateOnly(2026, 12, 4), new DateOnly(2027, 12, 3)), (window.PropertyId, window.From, window.To));
        _calendar.Verify(r => r.RecordAsync(CalendarChangeKind.DayRules, It.IsAny<IReadOnlyCollection<CalendarWindow>>(), null,
            It.IsAny<string?>(), It.IsAny<CancellationToken>(), null, null), Times.Once);
        _jobs.Verify(j => j.Create(It.Is<Job>(job => job.Type == typeof(CalendarChangeProcessJob)), It.IsAny<IState>()), Times.Once);
    }

    [Fact]
    public async Task Sync_AnAppliedSeasonalPrice_IsSent()
    {
        var propertyId = await SeedAsync(photos: 0, publishedAtLink: true);
        await RunAsync(propertyId);

        await using (var db = NewDb())
        {
            db.SeasonalPriceSuggestions.Add(new SeasonalPriceSuggestion
            {
                OrgId = OrgId,
                PropertyId = propertyId,
                StayDate = new DateOnly(2026, 12, 31),
                BasePrice = 97m,
                SuggestedPrice = 150m,
                Multiplier = 1.5m,
                AppliedPrice = 150m,
                AppliedAt = Now.UtcDateTime,
            });
            await db.SaveChangesAsync();
        }

        await RunAsync(propertyId);

        Assert.Single(_recorded);
    }

    [Fact]
    public async Task Sync_AListingWithChannels_QueuesARepublish_AndWaitsForTheJobToConfirmTheContent()
    {
        var propertyId = await SeedAsync(photos: 0, publishedAtLink: true);
        await using (var db = NewDb())
        {
            db.ListingChannelStates.Add(new ListingChannelState
            {
                OrgId = OrgId,
                PropertyId = propertyId,
                ChannelCode = "booking_xml",
                Status = ChannelPublishStatus.Published,
            });
            await db.SaveChangesAsync();
        }

        _push
            .Setup(p => p.RepublishAsync(propertyId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var db = NewDb();
                var row = await db.ListingChannelStates.SingleAsync();
                row.Status = ChannelPublishStatus.Sending;
                await db.SaveChangesAsync();
                return (IReadOnlyList<string>)new[] { "booking_xml" };
            });

        await RunAsync(propertyId);
        await RunAsync(propertyId);

        _push.Verify(p => p.RepublishAsync(propertyId, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.UpdatePropertyAsync(It.IsAny<string>(), It.IsAny<OctoratePropertyUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.GetPropertyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        await using var check = NewDb();
        Assert.Null((await check.OctorateListingMappings.SingleAsync()).ContentSyncedHash);
    }

    [Theory]
    [InlineData(ChannelPublishStatus.Sending)]
    [InlineData(ChannelPublishStatus.ToFix)]
    public async Task Sync_AListingWithChannels_DoesNotQueueAgainWhileThePreviousRepublishNeedsAttention(ChannelPublishStatus status)
    {
        var propertyId = await SeedAsync(photos: 0, publishedAtLink: true);
        await using (var db = NewDb())
        {
            db.ListingChannelStates.Add(new ListingChannelState
            {
                OrgId = OrgId,
                PropertyId = propertyId,
                ChannelCode = "booking_xml",
                Status = status,
            });
            await db.SaveChangesAsync();
        }

        await RunAsync(propertyId);

        _push.Verify(p => p.RepublishAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ManagedTargets_AreTheListingsPreparedOrDeclaredNew_NeverTheOwnersExistingOnes()
    {
        var prepared = await SeedAsync(photos: 0, accommodation: "1");
        var declaredNew = await SeedAsync(photos: 0, accommodation: "2", prepared: false, declaredNew: true);
        await SeedAsync(photos: 0, accommodation: "3", prepared: false);

        await using var db = NewDb();
        var targets = await OctorateListingAutoSync.ManagedTargetsAsync(db, OctorateEnvironment.Test, Ct);

        Assert.Equal(new[] { prepared, declaredNew }.Order(), targets.Select(t => t.PropertyId).Order());
        Assert.Empty(await OctorateListingAutoSync.ManagedTargetsAsync(db, OctorateEnvironment.Production, Ct));
    }

    private async Task RunAsync(Guid propertyId)
    {
        await using var db = NewDb();
        await Service(db).SyncAsync(OrgId, propertyId, Ct);
    }

    private OctorateListingAutoSync Service(AppDbContext db)
    {
        var clock = new FixedTimeProvider(Now);
        var photos = new PublicPhotoUrlService(_storage.Object);
        return new OctorateListingAutoSync(
            db,
            _client.Object,
            new OctorateOrgScope(NullTenantContext.Instance),
            _push.Object,
            _outside.Object,
            new OctorateContentReader(_client.Object),
            new ListingPhotoSync(db, _client.Object, photos, new ListingTodos(db, Mock.Of<IInternalActivityService>()), clock,
                NullLogger<ListingPhotoSync>.Instance),
            photos,
            _calendar.Object,
            _jobs.Object,
            Options.Create(new ListingChannelOptions()),
            Options.Create(new OctorateCalendarOptions()),
            clock,
            NullLogger<OctorateListingAutoSync>.Instance);
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options, NullTenantContext.Instance);

    private async Task<Guid> SeedAsync(
        int photos,
        string accommodation = Accommodation,
        bool prepared = true,
        bool declaredNew = false,
        bool publishedAtLink = false)
    {
        await using var db = NewDb();
        var property = new Property
        {
            OrgId = OrgId,
            OwnerId = "auth0|host",
            Name = "Florida Ascona",
            Address = "Via Collinetta 1",
            City = "Ascona",
            Description = "Casa sul lago",
            NightlyRate = 97m,
        };
        property.PhotoUrls = [.. Enumerable.Range(1, photos).Select(i => $"{PublicBase}properties/{property.Id}/photos/p{i}.jpg")];
        db.Properties.Add(property);

        var connection = await db.OctorateConnections.FirstOrDefaultAsync();
        if (connection is null)
        {
            connection = new OctorateConnection { OrgId = OrgId, Environment = OctorateEnvironment.Test, Status = OctorateConnectionStatus.Connected };
            db.OctorateConnections.Add(connection);
        }

        db.OctorateListingMappings.Add(new OctorateListingMapping
        {
            OrgId = OrgId,
            ConnectionId = connection.Id,
            OctorateAccommodationId = accommodation,
            OctorateProductId = Product,
            PropertyId = property.Id,
            Status = OctorateMappingStatus.Confirmed,
        });

        if (prepared)
        {
            db.OctoratePreparations.Add(new OctoratePreparation
            {
                OrgId = OrgId,
                PropertyId = property.Id,
                Environment = OctorateEnvironment.Test,
                Status = OctoratePreparationStatus.Ready,
                AccommodationId = accommodation,
            });
        }

        if (declaredNew)
        {
            db.OctorateInventoryIntents.Add(new OctorateInventoryIntent
            {
                OrgId = OrgId,
                PropertyId = property.Id,
                Scenario = OctorateInventoryScenario.NewInventory,
                ActorUserId = "auth0|host",
            });
        }

        if (publishedAtLink)
        {
            var process = new CalendarChangeProcess { OrgId = OrgId, Kind = CalendarChangeKind.Publication, State = CalendarChangeState.Sent };
            db.CalendarChangeProcesses.Add(process);
            db.CalendarChangeChunks.Add(new CalendarChangeChunk
            {
                OrgId = OrgId,
                ProcessId = process.Id,
                PropertyId = property.Id,
                FromDate = new DateOnly(2026, 12, 1),
                ToDate = new DateOnly(2026, 12, 31),
                State = CalendarChunkState.Confirmed,
            });
        }

        await db.SaveChangesAsync();
        return property.Id;
    }
}
