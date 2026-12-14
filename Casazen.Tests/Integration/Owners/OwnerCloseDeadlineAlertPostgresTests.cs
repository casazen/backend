using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class OwnerCloseDeadlineAlertPostgresTests
{
    [PostgresFact]
    public async Task CandidateOrganizations_OnPostgres_ReadsEveryKindOfCandidateInOneQuery_AndOnlyTheActiveOrgs()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var active = new Casazen.Core.Entities.Org { Slug = "close-alerts-active", Name = "Agenzia attiva" };
        var inactive = new Casazen.Core.Entities.Org { Slug = "close-alerts-inactive", Name = "Agenzia chiusa", IsActive = false };
        var otherMonth = new Casazen.Core.Entities.Org { Slug = "close-alerts-other-month", Name = "Agenzia di un altro mese" };
        db.Orgs.AddRange(active, inactive, otherMonth);
        db.F24Records.AddRange(
            new F24Record { OrgId = active.Id, ReferenceYear = 2026, ReferenceMonth = 2, TaxCode = "1919", TotalAmount = 120m },
            new F24Record { OrgId = inactive.Id, ReferenceYear = 2026, ReferenceMonth = 2, TaxCode = "1919", TotalAmount = 80m },
            new F24Record { OrgId = otherMonth.Id, ReferenceYear = 2026, ReferenceMonth = 1, TaxCode = "1919", TotalAmount = 50m });
        await db.SaveChangesAsync();
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts)).Returns(true);
        var service = new OwnerCloseDeadlineAlertService(
            db,
            Mock.Of<IOwnerPayoutService>(),
            Mock.Of<IOwnerAccountingService>(),
            Mock.Of<INotificationPreferenceService>(),
            Mock.Of<IInAppNotificationPublisher>(),
            flags.Object,
            TimeProvider.System,
            NullLogger<OwnerCloseDeadlineAlertService>.Instance);

        var candidates = await service.CandidateOrganizationsAsync(new DateOnly(2026, 3, 10));

        Assert.Equal([active.Id], candidates);
    }

    [PostgresFact]
    public async Task Alert_OnPostgres_WritesTheBellOfEachPersonOnce_AndOnlyForWhoChoseTheBell()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = new Casazen.Core.Entities.Org { Slug = "close-alerts-bell", Name = "Agenzia della campanella" };
        db.Orgs.Add(org);
        var withBell = Person(org.Id, "auth0|close-bell");
        var emailOnly = Person(org.Id, "auth0|close-email");
        db.Users.AddRange(withBell, emailOnly);
        await db.SaveChangesAsync();
        var payouts = new Mock<IOwnerPayoutService>();
        payouts.Setup(p => p.ReconcileAsync(org.Id, 2026, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaxReconciliation(2026, 120m, 0m, null, [new TaxPeriodReconciliation(1, 120m, null, null)]));
        var preferences = new Mock<INotificationPreferenceService>();
        preferences.Setup(p => p.ResolveAsync(It.IsAny<NotificationEventContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new NotificationRecipient(withBell.Id, withBell.Email, NotificationChannels.CounterOnly, NotificationChannels.None, null),
                new NotificationRecipient(emailOnly.Id, emailOnly.Email, NotificationChannels.Email, NotificationChannels.None, null),
            ]);
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts)).Returns(true);
        OwnerCloseDeadlineAlertService Service() => new(
            db,
            payouts.Object,
            Mock.Of<IOwnerAccountingService>(),
            preferences.Object,
            Mock.Of<IInAppNotificationPublisher>(),
            flags.Object,
            TimeProvider.System,
            NullLogger<OwnerCloseDeadlineAlertService>.Instance);

        var first = await Service().AlertAsync(org.Id, new DateOnly(2026, 2, 6));
        var second = await Service().AlertAsync(org.Id, new DateOnly(2026, 2, 7));

        Assert.Equal((1, 0), (first, second));
        var bell = await db.InAppNotifications.AsNoTracking().Where(n => n.OrgId == org.Id).ToListAsync();
        var entry = Assert.Single(bell);
        Assert.Equal(
            (withBell.Id, PushTypes.OwnerF24Deadline, PushDeliveryKeys.OwnerF24Deadline(org.Id, 2026, 1, OwnerCloseAlertStage.Soon), (Guid?)org.Id),
            (entry.UserId, entry.Type, entry.DeliveryKey, entry.EntityId));
    }

    private static User Person(Guid orgId, string id) => new()
    {
        Id = id,
        Email = $"{Guid.NewGuid():N}@example.com",
        FirstName = "Amministratore",
        LastName = "Agenzia",
        OrgId = orgId,
        IsActive = true,
    };
}
