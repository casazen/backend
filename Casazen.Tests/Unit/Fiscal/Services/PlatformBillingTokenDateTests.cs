using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Fiscal.Services;

public class PlatformBillingTokenDateTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task SaveAsync_TokenDate_SetWhenEnteredKeptWhenRetainedClearedWithTheToken()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"platform-token-date-{Guid.NewGuid()}").Options);
        var clock = new Clock();
        var service = new PlatformBillingSettingsService(db, Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Staging"),
            new ConfigurationBuilder().Build(), clock, null!, new TestFeatureFlags(FeatureFlags.StaffConsole,
                FeatureFlags.PlatformFiscalAutomation, FeatureFlags.SdiSubmission));

        var empty = await service.GetAsync(default);
        Assert.Null(empty.TokenSetAt);

        var entered = await service.SaveAsync(new PlatformSettingsUpdate(empty.Settings, Token: "test-token-1"), "staff", default);
        Assert.Equal(new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), entered.TokenSetAt);

        clock.Now = clock.Now.AddDays(10);
        var retained = await service.SaveAsync(new PlatformSettingsUpdate(entered.Settings), "staff", default);
        Assert.Equal(entered.TokenSetAt, retained.TokenSetAt);
        Assert.Equal(entered.TokenSetAt, (await service.GetAsync(default)).TokenSetAt);

        var replaced = await service.SaveAsync(new PlatformSettingsUpdate(retained.Settings, Token: "test-token-2"), "staff", default);
        Assert.Equal(new DateTime(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc), replaced.TokenSetAt);

        var cleared = await service.SaveAsync(new PlatformSettingsUpdate(replaced.Settings, ClearToken: true), "staff", default);
        Assert.False(cleared.HasToken);
        Assert.Null(cleared.TokenSetAt);
    }
}
