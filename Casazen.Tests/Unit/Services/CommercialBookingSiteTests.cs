using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public sealed class CommercialBookingSiteTests
{
    [Fact]
    public void PostgreSqlFiltersPublicListingsByCurrentWorkspaceSubscription()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=unused;Database=translation").Options);
        var sql = db.Properties.OnBookingSites(db, CommercialTestWorkspace.Configuration).Select(p => p.Id).ToQueryString();
        Assert.Contains("SubscriptionStatus", sql);
        Assert.Matches("\"PastDueSince\" >= @\\w+", sql);
        Assert.Contains("CommercialPaymentConfirmed", sql);
        Assert.Contains("PlanTier", sql);
    }

    [Fact]
    public async Task PublicListingsMatchTheWorkspaceEntitlementsAcrossPlansAndRevocations()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        foreach (var tier in Enum.GetValues<PlanTier>())
            foreach (var status in Enum.GetValues<SubscriptionStatus>())
            {
                var org = CommercialTestWorkspace.Create(Guid.NewGuid());
                org.PlanTier = tier;
                org.SubscriptionStatus = status;
                org.PastDueSince = DateTime.UtcNow.AddDays(-10);
                db.Orgs.Add(org);
                db.Properties.Add(new Property { OrgId = org.Id, OwnerId = "site-test", Name = "Casa", City = "Roma", Address = "Via Roma" });
            }

        await db.SaveChangesAsync();
        var configuration = CommercialTestWorkspace.Configuration;
        var expected = db.Orgs.AsEnumerable().Where(org => CommercialEntitlements.Resolve(org, configuration).Modules.Contains("direct-booking"))
            .Select(org => org.Id).Order().ToArray();
        var actual = await db.Properties.OnBookingSites(db, configuration).Select(p => p.OrgId).OrderBy(id => id).ToListAsync();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, actual);
    }
}
