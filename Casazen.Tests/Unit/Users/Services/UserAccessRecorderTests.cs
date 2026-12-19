using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Users.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Users.Services;

public class UserAccessRecorderTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RecordAsync_FlagOn_WritesTheAccessAtMostOncePerInterval()
    {
        await using var db = NewDb();
        db.Users.Add(new User { Id = "auth0|anna", Email = "anna@example.com" });
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(Start);
        var recorder = new UserAccessRecorder(db, new TestFeatureFlags(FeatureFlags.MemberLastAccess), clock);

        await recorder.RecordAsync("auth0|anna");
        clock.Advance(UserAccessRecorder.Interval - TimeSpan.FromMinutes(1));
        await recorder.RecordAsync("auth0|anna");
        Assert.Equal(Start.UtcDateTime, (await db.Users.AsNoTracking().SingleAsync()).LastAccessAt);

        clock.Advance(TimeSpan.FromMinutes(2));
        await recorder.RecordAsync("auth0|anna");
        Assert.Equal(Start.UtcDateTime + UserAccessRecorder.Interval + TimeSpan.FromMinutes(1), (await db.Users.AsNoTracking().SingleAsync()).LastAccessAt);
    }

    [Fact]
    public async Task RecordAsync_FlagOff_RecordsNothing()
    {
        await using var db = NewDb();
        db.Users.Add(new User { Id = "auth0|bruno", Email = "bruno@example.com" });
        await db.SaveChangesAsync();

        await new UserAccessRecorder(db, new TestFeatureFlags(), new FakeTimeProvider(Start)).RecordAsync("auth0|bruno");

        Assert.Null((await db.Users.AsNoTracking().SingleAsync()).LastAccessAt);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"UserAccess_{Guid.NewGuid()}").Options);
}
