using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class AdminServiceTests
{
    private static AppDbContext CreateInMemoryContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new AppDbContext(options);
    }

    /// <summary>
    /// Builds an <see cref="AppDbContext"/> wired to a REAL authenticated <see cref="ITenantContext"/>
    /// (filter ENABLED, scoped to <paramref name="callerOrgId"/>). This deliberately differs from
    /// <see cref="CreateInMemoryContext"/> / <c>new AppDbContext(options)</c>, which fall back to
    /// <c>NullTenantContext</c> and disable the global tenant filter — the very condition that
    /// masked the #202 F-H1 admin cross-org regression.
    /// </summary>
    private static AppDbContext CreateTenantScopedContext(string dbName, Guid callerOrgId)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new AppDbContext(options, new AuthenticatedTenantContext(callerOrgId));
    }

    private static AdminService CreateService(AppDbContext ctx, TimeProvider? clock = null) =>
        new AdminService(ctx, new Mock<ILogger<AdminService>>().Object, clock);

    private sealed class AuthenticatedTenantContext(Guid orgId) : ITenantContext
    {
        public Guid? OrgId { get; } = orgId;
        public bool FilterEnabled => true;
    }

    [Theory]
    [InlineData("2026-09-25T12:00:00Z")]
    [InlineData("2026-09-24T23:30:00Z")]
    public async Task GetStatsAsync_ArrivalsTodayAndTomorrow_CountsOnlyTomorrowAsUpcomingAtAnyHourUtc(string utcNow)
    {
        using var ctx = CreateInMemoryContext(nameof(GetStatsAsync_ArrivalsTodayAndTomorrow_CountsOnlyTomorrowAsUpcomingAtAnyHourUtc) + utcNow);
        var today = new DateTime(2026, 9, 25, 0, 0, 0, DateTimeKind.Utc);
        ctx.Bookings.AddRange(
            new Booking { OrgId = Guid.NewGuid(), PropertyId = Guid.NewGuid(), GuestId = Guid.NewGuid(), Status = BookingStatus.Confirmed, CheckInDate = today, CheckOutDate = today.AddDays(2) },
            new Booking { OrgId = Guid.NewGuid(), PropertyId = Guid.NewGuid(), GuestId = Guid.NewGuid(), Status = BookingStatus.Confirmed, CheckInDate = today.AddDays(1), CheckOutDate = today.AddDays(3) });
        await ctx.SaveChangesAsync();
        var clock = new FixedTimeProvider(DateTimeOffset.Parse(utcNow, CultureInfo.InvariantCulture));

        var stats = await CreateService(ctx, clock).GetStatsAsync();

        Assert.Equal(1, stats.UpcomingCheckIns);
    }

    [Fact]
    public async Task GetStatsAsync_EmptyDatabase_ReturnsZeroStats()
    {
        using var ctx = CreateInMemoryContext(nameof(GetStatsAsync_EmptyDatabase_ReturnsZeroStats));
        var service = CreateService(ctx);

        var stats = await service.GetStatsAsync();

        Assert.Equal(0, stats.TotalProperties);
        Assert.Equal(0, stats.TotalBookings);
        Assert.Equal(0m, stats.TotalRevenue);
        Assert.Equal(0, stats.CinTotal);
        Assert.Equal(0, stats.OtaNeverSynced);
    }

    [Fact]
    public async Task GetStatsAsync_WithProperties_ReturnsCinBreakdown()
    {
        using var ctx = CreateInMemoryContext(nameof(GetStatsAsync_WithProperties_ReturnsCinBreakdown));

        ctx.Properties.AddRange(
            new Property { Name = "P1", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "IT058091C27G5FFZDZ" },
            new Property { Name = "P2", OwnerId = "o1", Address = "a", City = "Roma", CinCode = null },
            new Property { Name = "P3", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "INVALID" },
            new Property { Name = "P4", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "IT123450123456789" }
        );
        await ctx.SaveChangesAsync();

        var service = CreateService(ctx);

        var stats = await service.GetStatsAsync();

        Assert.Equal(4, stats.CinTotal);
        Assert.Equal(1, stats.CinValid);
        Assert.Equal(1, stats.CinMissing);
        Assert.Equal(2, stats.CinInvalid);
    }

    [Fact]
    public async Task GetStatsAsync_AuthenticatedAdminContext_ReturnsPlatformWideTotalsAcrossAllOrgs()
    {
        // Regression for #202 F-H1. The global tenant filter must NOT scope platform-wide admin
        // reads. We exercise the REAL filter: AppDbContext is built with an authenticated
        // ITenantContext (scoped to orgA), NOT new AppDbContext(options) (NullTenantContext →
        // filter disabled), which is exactly what masked this bug. Two distinct orgs are seeded;
        // GetStatsAsync must aggregate BOTH orgs (IgnoreQueryFilters). Without the fix the caller's
        // org alone is counted (1 / 1 / 1 / €100) and every assertion below fails.
        var orgA = Guid.NewGuid();
        var orgB = Guid.NewGuid();
        using var ctx = CreateTenantScopedContext(
            nameof(GetStatsAsync_AuthenticatedAdminContext_ReturnsPlatformWideTotalsAcrossAllOrgs),
            callerOrgId: orgA);

        ctx.Orgs.AddRange(
            new OrgEntity { Id = orgA, Name = "Org A", Slug = "org-a", DisplayName = "Org A", ContactEmail = "a@x.io", PlanTier = PlanTier.Starter },
            new OrgEntity { Id = orgB, Name = "Org B", Slug = "org-b", DisplayName = "Org B", ContactEmail = "b@x.io", PlanTier = PlanTier.Pro });

        var propA = new Property { Id = Guid.NewGuid(), OrgId = orgA, OwnerId = "ownerA", Name = "A1", Address = "a", City = "Roma", CinCode = "IT058091C27G5FFZDZ", IsActive = true };
        var propB = new Property { Id = Guid.NewGuid(), OrgId = orgB, OwnerId = "ownerB", Name = "B1", Address = "b", City = "Milano", CinCode = "IT015146A12HOLV2MZ", IsActive = true };
        ctx.Properties.AddRange(propA, propB);

        var bookingA = new Booking { Id = Guid.NewGuid(), OrgId = orgA, PropertyId = propA.Id, GuestId = Guid.NewGuid(), Status = BookingStatus.Confirmed, CheckInDate = DateTime.UtcNow.AddDays(5), CheckOutDate = DateTime.UtcNow.AddDays(7) };
        var bookingB = new Booking { Id = Guid.NewGuid(), OrgId = orgB, PropertyId = propB.Id, GuestId = Guid.NewGuid(), Status = BookingStatus.Confirmed, CheckInDate = DateTime.UtcNow.AddDays(5), CheckOutDate = DateTime.UtcNow.AddDays(7) };
        ctx.Bookings.AddRange(bookingA, bookingB);

        ctx.Payments.AddRange(
            new Payment { Id = Guid.NewGuid(), OrgId = orgA, BookingId = bookingA.Id, Amount = 100m, Status = PaymentStatus.Completed },
            new Payment { Id = Guid.NewGuid(), OrgId = orgB, BookingId = bookingB.Id, Amount = 150m, Status = PaymentStatus.Completed });

        ctx.OtaIntegrations.AddRange(
            new OtaIntegration { OrgId = orgA, PropertyId = propA.Id, Platform = "Airbnb", ExternalPropertyId = "a" },
            new OtaIntegration { OrgId = orgB, PropertyId = propB.Id, Platform = "Booking", ExternalPropertyId = "b" });

        await ctx.SaveChangesAsync();

        // Guard: confirm the tenant filter really is engaged on this context (a filtered read sees
        // only the caller org's single property). This is what distinguishes the real filter from
        // the NullTenantContext path and proves the assertions below depend on IgnoreQueryFilters.
        Assert.Equal(1, await ctx.Properties.CountAsync());

        var service = CreateService(ctx);

        var stats = await service.GetStatsAsync();

        Assert.Equal(2, stats.TotalProperties);
        Assert.Equal(2, stats.TotalBookings);
        Assert.Equal(2, stats.UpcomingCheckIns);
        Assert.Equal(250m, stats.TotalRevenue);
        Assert.Equal(2, stats.CinTotal);
        Assert.Equal(2, stats.CinValid);
        Assert.Equal(2, stats.OtaNeverSynced);
    }

    [Fact]
    public async Task OtaSyncReport_MatchesCountersAcrossOrganizationsAndPages()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var org = Guid.NewGuid();
        using var ctx = CreateTenantScopedContext(nameof(OtaSyncReport_MatchesCountersAcrossOrganizationsAndPages), org);
        var other = Guid.NewGuid();
        foreach (var (tenant, platform, lastSync) in new[] {
            (org, "A", now.AddHours(-6)), (other, "B", now.AddHours(-7)),
            (other, "C", now.AddHours(-9)), (other, "D", default(DateTime))
        })
        {
            var property = new Property { OrgId = tenant, Name = platform, OwnerId = "owner", Address = "Via", City = "Roma" };
            ctx.Properties.Add(property);
            ctx.OtaIntegrations.Add(new OtaIntegration
            {
                OrgId = tenant,
                Property = property,
                Platform = platform,
                ExternalPropertyId = platform,
                LastSyncAt = lastSync
            });
        }
        await ctx.SaveChangesAsync();
        var service = CreateService(ctx, clock);
        var stats = await service.GetStatsAsync();
        var (failed, total) = await service.GetOtaSyncAsync("failed", 1, 1, default);
        Assert.Equal(2, total);
        Assert.Equal(stats.OtaFailed, total);
        Assert.Equal("C", Assert.Single(failed).PropertyName);
        var (second, _) = await service.GetOtaSyncAsync("failed", 2, 1, default);
        Assert.Equal("B", Assert.Single(second).Platform);
        var (never, neverTotal) = await service.GetOtaSyncAsync("neverSynced", 1, 20, default);
        Assert.Equal(stats.OtaNeverSynced, neverTotal);
        Assert.Null(Assert.Single(never).LastSyncAt);
        var (synced, syncedTotal) = await service.GetOtaSyncAsync("synced", 1, 20, default);
        Assert.Equal(stats.OtaSynced, syncedTotal);
        Assert.Equal("A", Assert.Single(synced).Platform);
    }

    [Fact]
    public async Task GetCinComplianceAsync_AuthenticatedAdminContext_ReturnsRowsAcrossAllOrgs()
    {
        // Companion to F-H1 for the CIN-compliance bypass site: the regulatory report must remain
        // platform-wide under an authenticated admin caller, not scoped to the caller's org.
        var orgA = Guid.NewGuid();
        var orgB = Guid.NewGuid();
        using var ctx = CreateTenantScopedContext(
            nameof(GetCinComplianceAsync_AuthenticatedAdminContext_ReturnsRowsAcrossAllOrgs),
            callerOrgId: orgA);

        ctx.Properties.AddRange(
            new Property { Id = Guid.NewGuid(), OrgId = orgA, OwnerId = "ownerA", Name = "A1", Address = "a", City = "Roma", CinCode = "IT058091C27G5FFZDZ" },
            new Property { Id = Guid.NewGuid(), OrgId = orgB, OwnerId = "ownerB", Name = "B1", Address = "b", City = "Milano", CinCode = null });
        await ctx.SaveChangesAsync();

        var service = CreateService(ctx);

        var (items, total) = await service.GetCinComplianceAsync(null, 1, 20);

        Assert.Equal(2, total);
        Assert.Equal(2, items.Count());
    }

    [Fact]
    public async Task GetCinComplianceAsync_FilterValid_ReturnsOnlyValidProperties()
    {
        using var ctx = CreateInMemoryContext(nameof(GetCinComplianceAsync_FilterValid_ReturnsOnlyValidProperties));

        ctx.Properties.AddRange(
            new Property { Name = "Valid", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "IT058091C27G5FFZDZ" },
            new Property { Name = "Missing", OwnerId = "o1", Address = "a", City = "Roma", CinCode = null },
            new Property { Name = "Invalid", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "INVALID" }
        );
        await ctx.SaveChangesAsync();

        var service = CreateService(ctx);

        var (items, total) = await service.GetCinComplianceAsync("valid", 1, 20);

        Assert.Equal(1, total);
        Assert.Single(items);
        Assert.Equal("valid", items.First().CinStatus);
    }

    [Fact]
    public async Task GetCinComplianceAsync_FilterMissing_ReturnsOnlyMissingProperties()
    {
        using var ctx = CreateInMemoryContext(nameof(GetCinComplianceAsync_FilterMissing_ReturnsOnlyMissingProperties));

        ctx.Properties.AddRange(
            new Property { Name = "Valid", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "IT058091C27G5FFZDZ" },
            new Property { Name = "Missing", OwnerId = "o1", Address = "a", City = "Roma", CinCode = null }
        );
        await ctx.SaveChangesAsync();

        var service = CreateService(ctx);

        var (items, total) = await service.GetCinComplianceAsync("missing", 1, 20);

        Assert.Equal(1, total);
        Assert.Equal("missing", items.First().CinStatus);
    }

    [Fact]
    public async Task GetCinComplianceAsync_FilterInvalid_ReturnsOnlyInvalidProperties()
    {
        using var ctx = CreateInMemoryContext(nameof(GetCinComplianceAsync_FilterInvalid_ReturnsOnlyInvalidProperties));

        ctx.Properties.AddRange(
            new Property { Name = "Valid", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "IT058091C27G5FFZDZ" },
            new Property { Name = "Invalid", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "BAD" }
        );
        await ctx.SaveChangesAsync();

        var service = CreateService(ctx);

        var (items, total) = await service.GetCinComplianceAsync("invalid", 1, 20);

        Assert.Equal(1, total);
        Assert.Equal("invalid", items.First().CinStatus);
    }

    [Fact]
    public async Task GetCinComplianceAsync_UnknownStatus_ThrowsArgumentException()
    {
        using var ctx = CreateInMemoryContext(nameof(GetCinComplianceAsync_UnknownStatus_ThrowsArgumentException));
        var service = CreateService(ctx);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.GetCinComplianceAsync("unknown-status", 1, 20));
    }

    [Fact]
    public async Task GetCinComplianceAsync_NullFilter_ReturnsAllProperties()
    {
        using var ctx = CreateInMemoryContext(nameof(GetCinComplianceAsync_NullFilter_ReturnsAllProperties));

        ctx.Properties.AddRange(
            new Property { Name = "P1", OwnerId = "o1", Address = "a", City = "Roma", CinCode = "IT058091C27G5FFZDZ" },
            new Property { Name = "P2", OwnerId = "o1", Address = "a", City = "Roma", CinCode = null }
        );
        await ctx.SaveChangesAsync();

        var service = CreateService(ctx);

        var (items, total) = await service.GetCinComplianceAsync(null, 1, 20);

        Assert.Equal(2, total);
    }

    [Fact]
    public async Task GetWorkspacesAsync_LongRentInternalFilter_ReturnsOnlyMatchingOrgsWithTheirValue()
    {
        var internalOrg = Guid.NewGuid();
        var customerOrg = Guid.NewGuid();
        using var ctx = CreateTenantScopedContext(nameof(GetWorkspacesAsync_LongRentInternalFilter_ReturnsOnlyMatchingOrgsWithTheirValue), customerOrg);
        ctx.Orgs.AddRange(
            new OrgEntity { Id = internalOrg, Name = "TEST Interna", Slug = "test-interna", DisplayName = "TEST Interna", ContactEmail = "interna@example.com", LongRentInternal = true },
            new OrgEntity { Id = customerOrg, Name = "TEST Cliente", Slug = "test-cliente", DisplayName = "TEST Cliente", ContactEmail = "cliente@example.com" });
        await ctx.SaveChangesAsync();
        var service = CreateService(ctx);

        var (internalOnly, internalTotal) = await service.GetWorkspacesAsync(null, null, null, 1, 20, default, longRentInternal: true);
        var (customers, customerTotal) = await service.GetWorkspacesAsync(null, null, null, 1, 20, default, longRentInternal: false);
        var (all, allTotal) = await service.GetWorkspacesAsync(null, null, null, 1, 20, default);

        Assert.Equal((1, internalOrg, true), (internalTotal, internalOnly.Single().Org.Id, internalOnly.Single().Org.LongRentInternal));
        Assert.Equal((1, customerOrg, false), (customerTotal, customers.Single().Org.Id, customers.Single().Org.LongRentInternal));
        Assert.Equal(2, allTotal);
        Assert.Equal(2, all.Count);
    }
}
