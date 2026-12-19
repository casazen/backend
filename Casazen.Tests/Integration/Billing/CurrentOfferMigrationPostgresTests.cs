using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Billing.Jobs;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Integration.Billing;

public class CurrentOfferMigrationPostgresTests
{
    private sealed class Flags(params string[] on) : IFeatureFlags
    {
        public bool IsEnabled(string flag) => on.Contains(flag);
    }

    [PostgresFact]
    public async Task ExecuteAsync_MeteredAgency_EndsTheUsageContractAndMovesUnderTheBillingLock()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = new Casazen.Core.Entities.Org
        {
            Slug = $"current-{Guid.NewGuid():N}",
            Name = "Agenzia a consumo",
            OrgType = OrgType.Host,
            PlanTier = PlanTier.Agency,
            IsAgency = true,
            CommercialCatalog = CommercialCatalogs.Addons2026,
            SubscriptionId = "sub_org",
            StripeCustomerId = "cus_org",
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialPaymentConfirmed = true,
            CommercialPaidAddonsJson = """["ai"]""",
        };
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        var events = new[] { "casazen_agency_units_v1_base" };
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgencyUsageContracts" ("SubscriptionId","OrgId","CustomerId","Events","StartedAt")
            VALUES ('sub_org',{org.Id},'cus_org',{events},{DateTime.UtcNow.AddMonths(-1)});
            """);
        var stripe = new CurrentOfferStripe();
        stripe.Subscribe(org.Id, "price_old_agency", "metered");

        var result = await new CurrentOfferMigrationJob(db, CurrentOfferStripe.Config(), new Flags(FeatureFlags.CurrentOfferOnly),
            NullLogger<CurrentOfferMigrationJob>.Instance, stripe.Client.Object).ExecuteAsync(CancellationToken.None);

        Assert.Equal(0, result.Skipped);
        var moved = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id);
        Assert.Equal((CommercialCatalogs.Base31, 1, """["ai"]"""), (moved.CommercialCatalog, moved.CommercialRoomAllowance, moved.CommercialPaidAddonsJson));
        var open = await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*)::int AS "Value" FROM "AgencyUsageContracts" WHERE "OrgId" = {org.Id} AND "EndedAt" IS NULL
            """).SingleAsync();
        Assert.Equal(0, open);
    }
}
