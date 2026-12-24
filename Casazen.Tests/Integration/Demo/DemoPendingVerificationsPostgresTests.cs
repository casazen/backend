using Casazen.Core.Authorization;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Identity;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Identity;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class DemoPendingVerificationsPostgresTests : IAsyncLifetime
{
    private static readonly DateTimeOffset At = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47];

    private readonly InMemoryFileStorage _storage = new();
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();
    private readonly TestFeatureFlags _flags = new(FeatureFlags.IdentityOperatorWorkbench);
    private readonly FixedTimeProvider _clock = new(At);
    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateMigratedAsync("demoverify");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private AppDbContext NewDb() => new(_database!.CreateOptions(), tenantContext: null, TestDataProtection.Shared);

    private IdentityReviewEvidenceStore Store(AppDbContext db) => new(
        db,
        _storage,
        _protection,
        _flags,
        Options.Create(new IdentityVerificationOptions()),
        Options.Create(new BiometricModelOptions()),
        Mock.Of<IFaceDetector>(),
        _clock,
        NullLogger<IdentityReviewEvidenceStore>.Instance,
        Mock.Of<IActivityLog>());

    private DemoEnvironmentService Service(AppDbContext db) =>
        new(
            db,
            _storage,
            Mock.Of<IPropertyComplianceStatusService>(),
            Options.Create(new ComplianceOptions()),
            Mock.Of<IDemoEnvironmentGate>(g => g.IsAvailable),
            NullLogger<DemoEnvironmentService>.Instance,
            _clock,
            Mock.Of<IServiceScopeFactory>(),
            Mock.Of<ICrmContactIndex>(),
            _flags,
            Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Development),
            Store(db));

    private VerificationQueueService Queue(AppDbContext db) => new(
        db,
        Mock.Of<IEmailQueue>(),
        new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = "https://site.example.test" })),
        Mock.Of<IGuestCheckInService>(),
        NullLogger<VerificationQueueService>.Instance,
        timeProvider: _clock,
        reviewEvidence: Store(db));

    private async Task<(Guid OrgId, string OwnerId)> DemoOrgAsync()
    {
        var kit = new OrgInvitationTestKit(() => _database!.CreateContext());
        var (org, owner) = await kit.SeedOwnerOrgAsync("auth0|demo-verify");
        await using var db = NewDb();
        db.DemoEnvironmentSettings.Add(new DemoEnvironmentSetting { Enabled = true, TemplateVersion = DemoShowcaseCatalog.Version, UpdatedAt = At.UtcDateTime });
        await db.SaveChangesAsync();
        return (org.Id, owner.Id);
    }

    private async Task ResetAsync(Guid orgId, string ownerId)
    {
        await using var db = NewDb();
        await Service(db).ResetAsync(orgId, DemoShowcaseCatalog.ResetConfirmation, removeUnpublished: false, ownerId);
    }

    private async Task<Dictionary<string, Guid>> ShowcaseBookingsAsync(Guid orgId)
    {
        var keys = DemoShowcaseCatalog.PendingVerifications.Select(v => v.BookingKey).ToList();
        await using var db = NewDb();
        return await db.TestDataMarkers.IgnoreQueryFilters()
            .Where(m => m.OrgId == orgId && m.EntityType == TestDataEntities.Booking && keys.Contains(m.TemplateKey!))
            .ToDictionaryAsync(m => m.TemplateKey!, m => m.EntityId);
    }

    [PostgresFact]
    public async Task Reset_PutsThreeVerificationsToDoInTheQueue_WithTheirPhotos()
    {
        var (orgId, ownerId) = await DemoOrgAsync();

        await ResetAsync(orgId, ownerId);

        var bookings = await ShowcaseBookingsAsync(orgId);
        await using var db = NewDb();
        var pending = await Queue(db).GetPendingVerificationsAsync(ownerId, new HostScope(orgId));
        Assert.Equal(bookings.Values.Order(), pending.Select(p => p.BookingId).Order());
        Assert.All(pending, p => Assert.Equal(VerificationStages.ToReview, p.Stage));

        var uncertain = Assert.Single(pending, p => p.BookingId == bookings["verifica-confronto-incerto"]);
        Assert.Contains(uncertain.Reasons, r =>
            r.Check == VerificationReasons.Checks.Similarity && r.Result == VerificationReasons.Results.BetweenThresholds);

        var store = Store(db);
        var scope = new HostScope(orgId);
        Assert.Equal(
            [IdentityEvidenceKind.DocumentFront, IdentityEvidenceKind.Selfie],
            (await store.ListAsync(scope, bookings["verifica-confronto-incerto"], CancellationToken.None))!.Select(e => e.Kind).Order());
        Assert.Equal(
            [IdentityEvidenceKind.DocumentFront],
            (await store.ListAsync(scope, bookings["verifica-consenso-negato"], CancellationToken.None))!.Select(e => e.Kind));
        Assert.Empty((await store.ListAsync(scope, bookings["verifica-aiuto-operatore"], CancellationToken.None))!);

        var session = await db.GuestCheckInSessions.IgnoreQueryFilters().SingleAsync(s => s.BookingId == bookings["verifica-confronto-incerto"]);
        var guest = (await db.Bookings.IgnoreQueryFilters().Include(b => b.Guest).SingleAsync(b => b.Id == session.BookingId)).Guest;
        var reading = await store.ReadReadingAsync(scope, session.BookingId, session.Id, ownerId, CancellationToken.None);
        Assert.Equal((guest.FirstName, guest.LastName), (reading!.FirstName, reading.LastName));

        var selfie = (await store.ListAsync(scope, bookings["verifica-confronto-incerto"], CancellationToken.None))!
            .Single(e => e.Kind == IdentityEvidenceKind.Selfie);
        var content = await store.ReadAsync(scope, bookings["verifica-confronto-incerto"], selfie.Id, ownerId, CancellationToken.None);
        Assert.Equal(PngSignature, content!.Bytes.Take(4));
    }

    [PostgresFact]
    public async Task Reset_Again_RemovesTheOldVerificationsLogsAndPhotos_AndSeedsThemAgain()
    {
        var (orgId, ownerId) = await DemoOrgAsync();
        await ResetAsync(orgId, ownerId);
        var first = await ShowcaseBookingsAsync(orgId);
        List<string> firstFiles;
        await using (var db = NewDb())
        {
            firstFiles = await db.IdentityReviewEvidences.IgnoreQueryFilters()
                .Where(e => first.Values.Contains(e.BookingId))
                .Select(e => e.StorageKey)
                .ToListAsync();
        }

        await ResetAsync(orgId, ownerId);

        var second = await ShowcaseBookingsAsync(orgId);
        Assert.Empty(first.Values.Intersect(second.Values));
        await using var check = NewDb();
        Assert.False(await check.BiometricVerificationLogs.IgnoreQueryFilters().AnyAsync(l => first.Values.Contains(l.BookingId)));
        Assert.False(await check.IdentityReviewEvidences.IgnoreQueryFilters().AnyAsync(e => first.Values.Contains(e.BookingId)));
        Assert.NotEmpty(firstFiles);
        foreach (var file in firstFiles)
            Assert.False(await _storage.ExistsAsync(StorageBucket.Private, file));
        Assert.Equal(3, (await Queue(check).GetPendingVerificationsAsync(ownerId, new HostScope(orgId))).Count);
    }

    private async Task<Guid> HouseAsync(Guid orgId, string ownerId, string name, string country)
    {
        await using var db = NewDb();
        var property = new Property
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            OwnerId = ownerId,
            Name = name,
            Address = "Via Test 1",
            City = country == "CH" ? "Lugano" : "Como",
            PostalCode = country == "CH" ? "6900" : "22010",
            Country = country,
            NightlyRate = 100m,
            MaxGuests = 4,
        };
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property.Id;
    }

    private async Task<Guid> StayAsync(Guid orgId, Guid propertyId, string email, int startsInDays)
    {
        await using var db = NewDb();
        var guest = new Guest { Id = Guid.NewGuid(), OrgId = orgId, FirstName = "Marta", LastName = "Prova", Email = email };
        var start = _clock.TodayInRome().AddDays(startsInDays);
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            PropertyId = propertyId,
            GuestId = guest.Id,
            CheckInDate = start,
            CheckOutDate = start.AddDays(3),
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            NumberOfGuests = 1,
            TotalPrice = 300m,
        };
        db.Guests.Add(guest);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        return booking.Id;
    }

    [PostgresFact]
    public async Task AddVerificationToReview_TakesTheNextStayOfATestGuestInAHouseThatKeepsPhotos_WithTheCheckInPhotosToValidate()
    {
        var (orgId, ownerId) = await DemoOrgAsync();
        var italy = await HouseAsync(orgId, ownerId, "Casa Lago TEST", "IT");
        var ticino = await HouseAsync(orgId, ownerId, "Casa Lugano TEST", "CH");
        await StayAsync(orgId, ticino, "ospite.ch@example.com", 1);
        await StayAsync(orgId, italy, "ospite.vero@gmail.com", 2);
        var first = await StayAsync(orgId, italy, "ospite.1@example.com", 3);
        var second = await StayAsync(orgId, italy, "Ospite.2@EXAMPLE.com", 5);

        DemoVerificationResult added;
        await using (var db = NewDb())
            added = await Service(db).AddVerificationToReviewAsync(orgId);

        Assert.Equal((DemoVerificationStatuses.Created, first, "Casa Lago TEST"), (added.Status, added.BookingId, added.PropertyName));
        await using (var db = NewDb())
        {
            var pending = Assert.Single(await Queue(db).GetPendingVerificationsAsync(ownerId, new HostScope(orgId)));
            Assert.Equal((first, VerificationStages.ToReview), (pending.BookingId, pending.Stage));
            Assert.Contains(pending.Reasons, r => r.Check == VerificationReasons.Checks.Similarity && r.Result == VerificationReasons.Results.BetweenThresholds);
            var photos = (await Store(db).ListAsync(new HostScope(orgId), first, CancellationToken.None))!;
            Assert.Equal([IdentityEvidenceKind.DocumentFront, IdentityEvidenceKind.Selfie], photos.Select(e => e.Kind).Order());
            Assert.All(photos, p => Assert.Equal(IdentityEvidenceSources.CheckIn, p.Source));
            Assert.True(await db.TestDataMarkers.IgnoreQueryFilters().AnyAsync(m =>
                m.OrgId == orgId && m.Origin == TestDataOrigins.Verification && m.EntityType == TestDataEntities.GuestCheckInSession));
        }

        await using (var db = NewDb())
            Assert.Equal(second, (await Service(db).AddVerificationToReviewAsync(orgId)).BookingId);
        await using (var db = NewDb())
            Assert.Equal(DemoVerificationStatuses.NoStay, (await Service(db).AddVerificationToReviewAsync(orgId)).Status);
    }

    [PostgresFact]
    public async Task AddVerificationToReview_TheWorkbenchIsOff_CreatesNothing()
    {
        var (orgId, ownerId) = await DemoOrgAsync();
        var italy = await HouseAsync(orgId, ownerId, "Casa Lago TEST", "IT");
        var stay = await StayAsync(orgId, italy, "ospite.1@example.com", 3);
        _flags.Set(FeatureFlags.IdentityOperatorWorkbench, false);

        await using var db = NewDb();
        var result = await Service(db).AddVerificationToReviewAsync(orgId);

        Assert.Equal(DemoVerificationStatuses.PhotosOff, result.Status);
        Assert.False(await db.GuestCheckInSessions.IgnoreQueryFilters().AnyAsync(s => s.BookingId == stay));
    }
}
