using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class DemoUndeliverableAddressPostgresTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [PostgresFact]
    public async Task Seed_SuppressesTheInventedAddressAsABounce_OnceAcrossResets_AndTheResetDeletesOnlyThatEntry()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var index = CrmTestIndex.Create();
        var template = Assert.Single(DemoShowcaseCatalog.Properties.SelectMany(p => p.Bookings), b => b.UndeliverableEmail);
        var (orgId, contactId) = await SeedAsync(database, index, template.Email);
        await using (var db = database.CreateContext())
        {
            db.SuppressionListEntries.Add(new SuppressionListEntry { OrgId = orgId, EmailHash = index.Hash("ospite.reale@example.com"), Source = "unsubscribe" });
            await db.SaveChangesAsync(Ct);
        }

        await using var provider = Services(database, index);
        await using (var db = database.CreateContext())
        {
            await Demo(db, provider, index).SeedUndeliverableAddressesAsync(orgId, Ct);
            await Demo(db, provider, index).SeedUndeliverableAddressesAsync(orgId, Ct);
        }

        await using (var verify = database.CreateContext())
        {
            var bounced = await verify.SuppressionListEntries.AsNoTracking()
                .SingleAsync(e => e.OrgId == orgId && e.EmailHash == index.Hash(ShowcaseBookingRules.NormalizeEmail(template.Email)), Ct);
            Assert.Equal(CrmContactRules.SuppressionSourceBounce, bounced.Source);
            var contact = await verify.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == contactId, Ct);
            Assert.Equal(CrmContactRules.ReasonUndeliverable, CrmReachability.DoubleOptIn.ReachabilityReason(contact));
            var marker = await verify.TestDataMarkers.AsNoTracking().SingleAsync(m => m.OrgId == orgId && m.EntityType == TestDataEntities.SuppressionListEntry, Ct);
            Assert.Equal((bounced.Id, TestDataOrigins.Showcase, template.Key), (marker.EntityId, marker.Origin, marker.TemplateKey));
        }

        await using (var db = database.CreateContext())
            await Demo(db, provider, index).RemoveShowcaseCrmAsync(orgId, Ct);

        await using (var verify = database.CreateContext())
        {
            var left = await verify.SuppressionListEntries.AsNoTracking().Where(e => e.OrgId == orgId).ToListAsync(Ct);
            Assert.Equal("unsubscribe", Assert.Single(left).Source);
            Assert.False(await verify.TestDataMarkers.AnyAsync(m => m.OrgId == orgId && m.EntityType == TestDataEntities.SuppressionListEntry, Ct));
        }
    }

    private static ServiceProvider Services(PostgresTestDatabase database, ICrmContactIndex index)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped(_ => Mock.Of<IBackgroundTenantScope>());
        services.AddScoped<ILogger<SuppressionService>>(_ => NullLogger<SuppressionService>.Instance);
        services.AddScoped<ISuppressionService>(sp => new SuppressionService(
            sp.GetRequiredService<AppDbContext>(), index, sp.GetRequiredService<ILogger<SuppressionService>>()));
        return services.BuildServiceProvider();
    }

    private static DemoEnvironmentService Demo(AppDbContext db, IServiceProvider provider, ICrmContactIndex index) => new(
        db,
        Mock.Of<IFileStorage>(),
        Mock.Of<IPropertyComplianceStatusService>(),
        Options.Create(new ComplianceOptions()),
        Mock.Of<IDemoEnvironmentGate>(),
        NullLogger<DemoEnvironmentService>.Instance,
        TimeProvider.System,
        provider.GetRequiredService<IServiceScopeFactory>(),
        index,
        new TestFeatureFlags(FeatureFlags.CrmMarketing),
        Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Development));

    private static async Task<(Guid OrgId, Guid ContactId)> SeedAsync(PostgresTestDatabase database, ICrmContactIndex index, string email)
    {
        var org = new OrgEntity
        {
            Name = "Demo",
            DisplayName = "Demo",
            Slug = $"demo-bounce-{Guid.NewGuid():N}",
            ContactEmail = "host@example.test",
            IsActive = true,
        };
        var contact = new GuestContact
        {
            OrgId = org.Id,
            Channel = GuestContactChannel.Email,
            Value = email,
            ValueHash = index.Hash(ShowcaseBookingRules.NormalizeEmail(email)),
            Origin = GuestContactOrigin.DirectBooking,
            LegalBasis = GuestContactLegalBasis.SoftOptIn,
        };
        await using var db = database.CreateContext();
        db.Orgs.Add(org);
        db.GuestContacts.Add(contact);
        await db.SaveChangesAsync(Ct);
        return (org.Id, contact.Id);
    }
}
