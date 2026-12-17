using Casazen.Core.Authorization;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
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
}
