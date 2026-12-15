using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// The channel of each organization's electronic invoices to the SDI (decision of 2026-12-04): its own service until it chooses CasaZen's, a change recorded once in its activity
/// log, and the count of the files sent for each organization in a month of Rome, which the staff reconciles with the intermediary's bill.
/// </summary>
public class SdiChannelServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Channel_IsOwnUntilChosen_AndAChangeIsRecordedOnce()
    {
        await using var db = NewDb();
        var org = await SeedOrgAsync(db, "TEST Agenzia");
        var service = Service(db);

        Assert.Equal(new SdiChannelSetting(SdiChannel.Own, null), await service.GetAsync(org));

        var chosen = await service.SetAsync(org, SdiChannel.CasaZen, "auth0|owner");
        Assert.Equal(new SdiChannelSetting(SdiChannel.CasaZen, Now.UtcDateTime), chosen);
        var stored = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org);
        Assert.Equal((SdiChannel.CasaZen, (DateTime?)Now.UtcDateTime, "auth0|owner"), (stored.SdiChannel, stored.SdiChannelChangedAt, stored.SdiChannelChangedByUserId));

        var again = Service(db, Now.AddHours(1));
        Assert.Equal(chosen, await again.SetAsync(org, SdiChannel.CasaZen, "auth0|owner"));

        var entry = Assert.Single(await db.OrgActivityEntries.AsNoTracking().ToListAsync());
        Assert.Equal((org, OrgActivityType.OrgSettingsChanged, "auth0|owner"), (entry.OrgId, entry.Type, entry.ActorUserId));
        Assert.Contains(SdiChannelService.ActivityPart, entry.DetailsJson, StringComparison.Ordinal);

        Assert.Equal(SdiChannel.Own, (await again.SetAsync(org, SdiChannel.Own, null)).Channel);
        Assert.Equal(2, await db.OrgActivityEntries.CountAsync());
    }

    [Fact]
    public async Task Channel_OfAnOrgThatDoesNotExist_IsNotFound()
    {
        await using var db = NewDb();

        var read = await Assert.ThrowsAsync<NotFoundException>(() => Service(db).GetAsync(Guid.NewGuid()));
        var write = await Assert.ThrowsAsync<NotFoundException>(() => Service(db).SetAsync(Guid.NewGuid(), SdiChannel.CasaZen, null));

        Assert.Equal(("org_not_found", "org_not_found"), (read.Code, write.Code));
    }

    [Fact]
    public async Task Usage_CountsTheFilesOfAMonthOfRome_ForEachOrg_WithTheOrgsOnCasazensChannelThatSentNothing()
    {
        await using var db = NewDb();
        var busy = await SeedOrgAsync(db, "TEST Agenzia", SdiChannel.CasaZen);
        var quiet = await SeedOrgAsync(db, "TEST Host", SdiChannel.CasaZen);
        var formerly = await SeedOrgAsync(db, "TEST Ex", SdiChannel.Own);
        await SeedOrgAsync(db, "TEST Proprio", SdiChannel.Own);

        // 2026-11-30 23:30 UTC is already 1 December in Rome; 2026-12-31 23:30 UTC is already January.
        await AttemptAsync(db, busy, new DateTime(2026, 11, 30, 23, 30, 0, DateTimeKind.Utc), accepted: true);
        await AttemptAsync(db, busy, new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc), accepted: false);
        await AttemptAsync(db, busy, new DateTime(2026, 12, 10, 9, 5, 0, DateTimeKind.Utc), accepted: true);
        await AttemptAsync(db, busy, new DateTime(2026, 12, 31, 23, 30, 0, DateTimeKind.Utc), accepted: true);
        await AttemptAsync(db, busy, new DateTime(2026, 11, 30, 22, 30, 0, DateTimeKind.Utc), accepted: true);
        await AttemptAsync(db, formerly, new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc), accepted: true);

        var usage = await Service(db).UsageAsync(2026, 12);

        Assert.Equal(
            [(busy, SdiChannel.CasaZen, 3, 2, 1), (formerly, SdiChannel.Own, 1, 1, 0), (quiet, SdiChannel.CasaZen, 0, 0, 0)],
            usage.Select(u => (u.OrgId, u.Channel, u.Attempts, u.Accepted, u.Refused)).ToList());
    }

    private static SdiChannelService Service(AppDbContext db, DateTimeOffset? now = null)
    {
        var clock = new FakeTimeProvider(now ?? Now);
        return new SdiChannelService(db, clock, NullLogger<SdiChannelService>.Instance, new ActivityLog(db, clock));
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"SdiChannel_{Guid.NewGuid()}").Options, new SdiTenant(), TestDataProtection.Shared);

    private static async Task<Guid> SeedOrgAsync(AppDbContext db, string name, SdiChannel channel = SdiChannel.Own)
    {
        var org = new OrgEntity
        {
            Name = name,
            Slug = $"test-{Guid.NewGuid():N}"[..20],
            DisplayName = name,
            ContactEmail = "test@example.com",
            SdiChannel = channel,
        };
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        return org.Id;
    }

    private static async Task AttemptAsync(AppDbContext db, Guid orgId, DateTime at, bool accepted)
    {
        db.SdiSubmissionAttempts.Add(new SdiSubmissionAttempt
        {
            OrgId = orgId,
            FiscalDocumentId = Guid.NewGuid(),
            AttemptedAt = at,
            Accepted = accepted,
            ErrorCode = accepted ? null : "issuer_pending",
            Provider = "test",
        });
        await db.SaveChangesAsync();
    }
}
