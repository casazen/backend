using System.Reflection;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.BackgroundJobs;
using Hangfire;
using Hangfire.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class OwnerCloseDeadlineScheduleTests
{
    private static readonly Guid Org = Guid.Parse("0f0e0d0c-0b0a-4909-8807-060504030201");

    private static OwnerCloseDeadlineFacts Facts(
        decimal monthWithholding = 120m,
        bool f24Exists = false,
        bool f24Settled = false,
        decimal yearWithholding = 0m,
        bool cuFiled = false,
        int stillOpen = 0) =>
        new(monthWithholding, f24Exists, f24Settled, yearWithholding, cuFiled, stillOpen);

    [Theory]
    [InlineData("2026-02-05", null, null)]
    [InlineData("2026-02-06", OwnerCloseAlertStage.Soon, PushTypes.OwnerF24Deadline)]
    [InlineData("2026-02-12", OwnerCloseAlertStage.Soon, PushTypes.OwnerF24Deadline)]
    [InlineData("2026-02-13", OwnerCloseAlertStage.LastDays, PushTypes.OwnerF24Deadline)]
    [InlineData("2026-02-16", OwnerCloseAlertStage.LastDays, PushTypes.OwnerF24Deadline)]
    [InlineData("2026-02-17", OwnerCloseAlertStage.Overdue, PushTypes.OwnerF24Overdue)]
    public void Due_TheF24OfThePreviousMonth_IsToldTenAndThreeDaysBeforeThe16th_AndOnceLate(string day, OwnerCloseAlertStage? stage, string? type)
    {
        var alerts = OwnerCloseDeadlines.Due(Org, DateOnly.Parse(day), Facts());

        if (stage is null)
        {
            Assert.Empty(alerts);
            return;
        }

        var alert = Assert.Single(alerts);
        Assert.Equal((type, stage, new DateOnly(2026, 2, 16)), (alert.Type, alert.Stage, alert.DueDate));
        Assert.Equal(PushDeliveryKeys.OwnerF24Deadline(Org, 2026, 1, stage.Value), alert.DeliveryKey);
    }

    [Fact]
    public void Due_EachStageHasItsOwnKey_AndTheSameStageTheSameKeyEveryDay()
    {
        var soon = OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 6), Facts()).Single().DeliveryKey;
        var soonAgain = OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 9), Facts()).Single().DeliveryKey;
        var last = OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 14), Facts()).Single().DeliveryKey;

        Assert.Equal(soon, soonAgain);
        Assert.NotEqual(soon, last);
        Assert.Equal($"owner-f24:{Org:N}:2026-01:soon", soon);
    }

    [Fact]
    public void Due_TheF24OfDecember_IsDueInJanuary()
    {
        var alert = OwnerCloseDeadlines.Due(Org, new DateOnly(2027, 1, 14), Facts()).Single();

        Assert.Equal(new DateOnly(2027, 1, 16), alert.DueDate);
        Assert.Equal(PushDeliveryKeys.OwnerF24Deadline(Org, 2026, 12, OwnerCloseAlertStage.LastDays), alert.DeliveryKey);
    }

    [Fact]
    public void Due_AnF24PaidOrFiled_IsNeverTold()
    {
        Assert.Empty(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 14), Facts(f24Exists: true, f24Settled: true)));
        Assert.Empty(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 20), Facts(f24Exists: true, f24Settled: true)));
    }

    [Fact]
    public void Due_NoWithholding_ButAnF24StillToPay_IsTold_AndNoWithholdingAndNoF24_IsNot()
    {
        Assert.Single(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 14), Facts(monthWithholding: 0m, f24Exists: true)));
        Assert.Empty(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 14), Facts(monthWithholding: 0m)));
    }

    [Theory]
    [InlineData("2026-02-28", null)]
    [InlineData("2026-03-06", OwnerCloseAlertStage.Soon)]
    [InlineData("2026-03-13", OwnerCloseAlertStage.LastDays)]
    [InlineData("2026-03-17", OwnerCloseAlertStage.Overdue)]
    [InlineData("2026-04-02", null)]
    public void Due_TheCertificazioneUnicaOfThePreviousYear_IsToldOnlyInMarch(string day, OwnerCloseAlertStage? stage)
    {
        var facts = Facts(monthWithholding: 0m, yearWithholding: 900m);

        var alerts = OwnerCloseDeadlines.Due(Org, DateOnly.Parse(day), facts);

        if (stage is null)
        {
            Assert.Empty(alerts);
            return;
        }

        var alert = Assert.Single(alerts);
        Assert.Equal(stage == OwnerCloseAlertStage.Overdue ? PushTypes.OwnerCuOverdue : PushTypes.OwnerCuDeadline, alert.Type);
        Assert.Equal(new DateOnly(2026, 3, 16), alert.DueDate);
        Assert.Equal(PushDeliveryKeys.OwnerCuDeadline(Org, 2025, stage!.Value), alert.DeliveryKey);
    }

    [Fact]
    public void Due_ACertificazioneUnicaAlreadyFiled_OrAYearWithoutWithholding_IsNotTold()
    {
        Assert.Empty(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 3, 13), Facts(monthWithholding: 0m, yearWithholding: 900m, cuFiled: true)));
        Assert.Empty(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 3, 13), Facts(monthWithholding: 0m, yearWithholding: 0m)));
    }

    [Fact]
    public void Due_TheOwnersStillOpen_AreToldFromThe10th_OncePerMonth()
    {
        var facts = Facts(monthWithholding: 0m, stillOpen: 2);

        Assert.Empty(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 9), facts));
        var tenth = Assert.Single(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 10), facts));
        var later = Assert.Single(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 25), facts));
        Assert.Equal((PushTypes.OwnerCloseReminder, tenth.DeliveryKey), (later.Type, later.DeliveryKey));
        Assert.Equal($"owner-close:{Org:N}:2026-01:open", tenth.DeliveryKey);
        Assert.Empty(OwnerCloseDeadlines.Due(Org, new DateOnly(2026, 2, 25), Facts(monthWithholding: 0m, stillOpen: 0)));
    }

    [Fact]
    public void DeliveryKeys_FitTheColumnOfTheBell()
    {
        var keys = new[]
        {
            PushDeliveryKeys.OwnerF24Deadline(Org, 2026, 12, OwnerCloseAlertStage.Overdue),
            PushDeliveryKeys.OwnerCuDeadline(Org, 2026, OwnerCloseAlertStage.LastDays),
            PushDeliveryKeys.OwnerCloseReminder(Org, 2026, 1),
        };

        Assert.All(keys, key => Assert.InRange(key.Length, 1, InAppNotification.DeliveryKeyMaxLength));
        Assert.All(
            new[] { PushTypes.OwnerF24Deadline, PushTypes.OwnerF24Overdue, PushTypes.OwnerCuDeadline, PushTypes.OwnerCuOverdue, PushTypes.OwnerCloseReminder },
            type => Assert.InRange(type.Length, 1, InAppNotification.TypeMaxLength));
    }
}

public class OwnerCloseDeadlineAlertServiceTests
{
    private static readonly DateOnly MidFebruary = new(2026, 2, 14);

    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private readonly Mock<IOwnerPayoutService> _payouts = new();
    private readonly Mock<IOwnerAccountingService> _accounting = new();
    private readonly Mock<INotificationPreferenceService> _preferences = new();
    private readonly Mock<IInAppNotificationPublisher> _publisher = new();
    private readonly List<NotificationEventContext> _asked = [];

    private static readonly NotificationRecipient Owner = new("auth0|owner", "owner@example.com", NotificationChannels.CounterOnly | NotificationChannels.MobilePush, NotificationChannels.None, null);
    private static readonly NotificationRecipient Admin = new("auth0|admin", "admin@example.com", NotificationChannels.CounterOnly, NotificationChannels.None, null);
    private static readonly NotificationRecipient EmailOnly = new("auth0|email-only", "email@example.com", NotificationChannels.Email, NotificationChannels.None, null);

    public OwnerCloseDeadlineAlertServiceTests()
    {
        _preferences.Setup(p => p.ResolveAsync(It.IsAny<NotificationEventContext>(), It.IsAny<CancellationToken>()))
            .Callback<NotificationEventContext, CancellationToken>((context, _) => _asked.Add(context))
            .ReturnsAsync([Owner, Admin, EmailOnly]);
        _payouts.Setup(p => p.ReconcileAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, int year, CancellationToken _) => new TaxReconciliation(year, 0m, 0m, null, []));
        _accounting.Setup(a => a.GetReadinessAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, int year, int month, CancellationToken _) => new OwnerCloseReadiness(year, month, [], []));
    }

    private OwnerCloseDeadlineAlertService Service(bool flagOn = true)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts)).Returns(flagOn);
        return new OwnerCloseDeadlineAlertService(
            _db,
            _payouts.Object,
            _accounting.Object,
            _preferences.Object,
            _publisher.Object,
            flags.Object,
            new FixedClock(new DateTimeOffset(2026, 2, 14, 6, 40, 0, TimeSpan.Zero)),
            NullLogger<OwnerCloseDeadlineAlertService>.Instance);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private List<InAppNotification> Bell() => [.. _db.InAppNotifications.AsNoTracking().OrderBy(n => n.UserId).ThenBy(n => n.DeliveryKey)];

    private async Task<Guid> OrgAsync(bool active = true)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var org = HostScopeScenario.NewOrg("Agenzia", $"agenzia-{suffix}");
        org.IsActive = active;
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync();
        return org.Id;
    }

    private void Withholding(Guid orgId, int year, int month, string jurisdiction = "IT", TaxDecision decision = TaxDecision.Applicable) =>
        _db.TaxObligationEvidence.Add(new TaxObligationEvidence
        {
            OrgId = orgId,
            Decision = decision,
            Jurisdiction = jurisdiction,
            Amount = 120m,
            PeriodYear = year,
            PeriodMonth = month,
            PaidOn = new DateOnly(year, month, 20),
            IdempotencyKey = Guid.NewGuid().ToString("N"),
        });

    [Fact]
    public async Task CandidateOrganizations_AreTheActiveOrgsWithItalianWithholdingOrAnF24OfThePreviousMonth()
    {
        var withholding = await OrgAsync();
        var withF24 = await OrgAsync();
        var swiss = await OrgAsync();
        var otherMonth = await OrgAsync();
        var inactive = await OrgAsync(active: false);
        Withholding(withholding, 2026, 1);
        _db.F24Records.Add(new F24Record { OrgId = withF24, ReferenceYear = 2026, ReferenceMonth = 1, TaxCode = "1919" });
        Withholding(swiss, 2026, 1, jurisdiction: "CH-TI");
        Withholding(otherMonth, 2025, 12);
        Withholding(inactive, 2026, 1);
        await _db.SaveChangesAsync();

        var candidates = await Service().CandidateOrganizationsAsync(new DateOnly(2026, 2, 6));

        Assert.Equal(new[] { withholding, withF24 }.Order(), candidates);
    }

    [Fact]
    public async Task CandidateOrganizations_FromThe10th_AlsoTheOrgsThatPostedTheAccountsOfTheirOwnersLately()
    {
        var posting = await OrgAsync();
        var stopped = await OrgAsync();
        _db.OwnerLedgerEntries.Add(new OwnerLedgerEntry { OrgId = posting, PeriodYear = 2025, PeriodMonth = 12, IdempotencyKey = "a", OriginalCurrency = "EUR", StatementCurrency = "EUR" });
        _db.OwnerLedgerEntries.Add(new OwnerLedgerEntry { OrgId = stopped, PeriodYear = 2025, PeriodMonth = 10, IdempotencyKey = "b", OriginalCurrency = "EUR", StatementCurrency = "EUR" });
        await _db.SaveChangesAsync();

        Assert.Empty(await Service().CandidateOrganizationsAsync(new DateOnly(2026, 2, 9)));
        Assert.Equal([posting], await Service().CandidateOrganizationsAsync(new DateOnly(2026, 2, 10)));
    }

    [Fact]
    public async Task CandidateOrganizations_InMarch_AlsoTheOrgsWithWithholdingInThePreviousYear()
    {
        var lastYear = await OrgAsync();
        Withholding(lastYear, 2025, 6);
        await _db.SaveChangesAsync();

        Assert.Empty(await Service().CandidateOrganizationsAsync(new DateOnly(2026, 2, 20)));
        Assert.Equal([lastYear], await Service().CandidateOrganizationsAsync(new DateOnly(2026, 3, 2)));
    }

    [Fact]
    public async Task TheFlagOff_FindsNoOrg_AndTellsNothing()
    {
        var org = await OrgAsync();
        Withholding(org, 2026, 1);
        await _db.SaveChangesAsync();

        Assert.Empty(await Service(flagOn: false).CandidateOrganizationsAsync(MidFebruary));
        Assert.Equal(0, await Service(flagOn: false).AlertAsync(org, MidFebruary));
        Assert.Empty(_asked);
        Assert.Empty(Bell());
    }

    [Fact]
    public async Task Alert_AnF24StillToPay_IsWrittenToTheBellOfWhoTheLegalDeadlinesReach_OnlyOnce()
    {
        var org = await OrgAsync();
        _payouts.Setup(p => p.ReconcileAsync(org, 2026, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaxReconciliation(2026, 120m, 0m, null, [new TaxPeriodReconciliation(1, 120m, null, null)]));

        var told = await Service().AlertAsync(org, MidFebruary);
        var toldAgain = await Service().AlertAsync(org, MidFebruary);

        Assert.Equal((2, 0), (told, toldAgain));
        var context = _asked[0];
        Assert.Equal((org, NotificationEventType.LegalDeadline, (Guid?)null), (context.OrgId, context.EventType, context.PropertyId));
        var key = PushDeliveryKeys.OwnerF24Deadline(org, 2026, 1, OwnerCloseAlertStage.LastDays);
        Assert.Equal(
            [(Admin.UserId, PushTypes.OwnerF24Deadline, key), (Owner.UserId, PushTypes.OwnerF24Deadline, key)],
            Bell().Select(n => (n.UserId, n.Type, n.DeliveryKey)));
        Assert.All(Bell(), n => Assert.Equal((org, (Guid?)org, new DateTime(2026, 2, 14, 6, 40, 0, DateTimeKind.Utc)), (n.OrgId, n.EntityId, n.CreatedAt)));
        _publisher.Verify(p => p.PublishAsync(Owner.UserId, PushTypes.OwnerF24Deadline, org, It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Verify(p => p.PublishAsync(Admin.UserId, PushTypes.OwnerF24Deadline, org, It.IsAny<CancellationToken>()), Times.Once);
        _publisher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(TaxFilingState.Submitted, false)]
    [InlineData(TaxFilingState.Accepted, false)]
    [InlineData(TaxFilingState.Generated, true)]
    public async Task Alert_AnF24Paid_OrSubmitted_IsNotTold(TaxFilingState state, bool paid)
    {
        var org = await OrgAsync();
        _db.F24Records.Add(new F24Record
        {
            OrgId = org,
            ReferenceYear = 2026,
            ReferenceMonth = 1,
            TaxCode = "1919",
            TotalAmount = 120m,
            FilingState = state,
            PaidAt = paid ? new DateTime(2026, 2, 12, 9, 0, 0, DateTimeKind.Utc) : null,
        });
        await _db.SaveChangesAsync();
        _payouts.Setup(p => p.ReconcileAsync(org, 2026, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaxReconciliation(2026, 120m, 120m, null, [new TaxPeriodReconciliation(1, 120m, 120m, state)]));

        Assert.Equal(0, await Service().AlertAsync(org, MidFebruary));
        Assert.Empty(_asked);
        Assert.Empty(Bell());
    }

    [Fact]
    public async Task Alert_TheOwnersOfThePreviousMonthStillOpen_AreToldFromThe10th()
    {
        var org = await OrgAsync();
        _accounting.Setup(a => a.GetReadinessAsync(org, 2026, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OwnerCloseReadiness(2026, 1, [], [
                new OwnerPeriodReadiness(Guid.NewGuid(), OwnerClosePeriodStatus.Closed, false, 1, OwnerStatementVersionStatus.Published, []),
                new OwnerPeriodReadiness(Guid.NewGuid(), OwnerClosePeriodStatus.Open, false, 1, OwnerStatementVersionStatus.Approved, []),
            ]));

        await Service().AlertAsync(org, new DateOnly(2026, 2, 9));
        _accounting.Verify(a => a.GetReadinessAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        await Service().AlertAsync(org, new DateOnly(2026, 2, 10));

        Assert.All(Bell(), n => Assert.Equal((PushDeliveryKeys.OwnerCloseReminder(org, 2026, 1), PushTypes.OwnerCloseReminder), (n.DeliveryKey, n.Type)));
        Assert.Equal(2, Bell().Count);
    }

    [Fact]
    public async Task Alert_InMarch_TheCertificazioneUnicaOfThePreviousYear_UnlessItsDataAreFiled()
    {
        var org = await OrgAsync();
        _payouts.Setup(p => p.ReconcileAsync(org, 2025, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaxReconciliation(2025, 900m, 900m, null, []));

        await Service().AlertAsync(org, new DateOnly(2026, 3, 13));
        _payouts.Setup(p => p.GetAnnualDatasetAsync(org, 2025, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaxReportingDataset { OrgId = org, Year = 2025, FilingState = TaxFilingState.Submitted });
        await Service().AlertAsync(org, new DateOnly(2026, 3, 17));

        Assert.All(Bell(), n => Assert.Equal((PushDeliveryKeys.OwnerCuDeadline(org, 2025, OwnerCloseAlertStage.LastDays), PushTypes.OwnerCuDeadline), (n.DeliveryKey, n.Type)));
        Assert.Equal(2, Bell().Count);
    }
}

public class OwnerCloseDeadlineAlertsJobTests
{
    private static readonly DateOnly Today = new(2026, 2, 14);

    private sealed class EnteredRecorder(List<Guid> entered) : IBackgroundTenantScope
    {
        public void EnterOrg(Guid orgId) => entered.Add(orgId);
    }

    private static OwnerCloseDeadlineAlertsJob JobOver(Mock<IOwnerCloseDeadlineAlertService> alerts, List<Guid> entered, bool flagOn = true)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts)).Returns(flagOn);
        var services = new ServiceCollection()
            .AddSingleton(alerts.Object)
            .AddScoped<IBackgroundTenantScope>(_ => new EnteredRecorder(entered))
            .BuildServiceProvider();
        return new OwnerCloseDeadlineAlertsJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            flags.Object,
            NullLogger<OwnerCloseDeadlineAlertsJob>.Instance,
            new FakeTimeProvider(new DateTimeOffset(2026, 2, 14, 6, 40, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task Execute_EachCandidateOrg_IsToldInAScopeOfItsOwnUnderItsOwnTenant()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var entered = new List<Guid>();
        var alerts = new Mock<IOwnerCloseDeadlineAlertService>();
        alerts.Setup(a => a.CandidateOrganizationsAsync(Today, It.IsAny<CancellationToken>())).ReturnsAsync([first, second]);
        alerts.Setup(a => a.AlertAsync(It.IsAny<Guid>(), Today, It.IsAny<CancellationToken>())).ReturnsAsync(1);

        await JobOver(alerts, entered).ExecuteAsync(CancellationToken.None);

        Assert.Equal([first, second], entered);
        alerts.Verify(a => a.AlertAsync(first, Today, It.IsAny<CancellationToken>()), Times.Once);
        alerts.Verify(a => a.AlertAsync(second, Today, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_AnOrgThatFails_DoesNotStopTheOthers_AndTheRunFailsAtTheEnd()
    {
        var broken = Guid.NewGuid();
        var fine = Guid.NewGuid();
        var alerts = new Mock<IOwnerCloseDeadlineAlertService>();
        alerts.Setup(a => a.CandidateOrganizationsAsync(Today, It.IsAny<CancellationToken>())).ReturnsAsync([broken, fine]);
        alerts.Setup(a => a.AlertAsync(broken, Today, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("the database is down"));
        alerts.Setup(a => a.AlertAsync(fine, Today, It.IsAny<CancellationToken>())).ReturnsAsync(0);

        var error = await Assert.ThrowsAsync<AggregateException>(() => JobOver(alerts, []).ExecuteAsync(CancellationToken.None));

        Assert.Single(error.InnerExceptions);
        alerts.Verify(a => a.AlertAsync(fine, Today, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_WithTheFlagOff_DoesNothing()
    {
        var alerts = new Mock<IOwnerCloseDeadlineAlertService>(MockBehavior.Strict);

        await JobOver(alerts, [], flagOn: false).ExecuteAsync(CancellationToken.None);

        alerts.VerifyNoOtherCalls();
    }

    [Fact]
    public void Configure_TheFlagOn_SchedulesTheJobEveryDayAt0740InRome_AndItNeverRunsTwiceAtOnce()
    {
        var (manager, scheduled) = Manager();

        RecurringJobsRegistration.Configure(manager.Object, Flags(on: true));

        var job = scheduled[OwnerCloseDeadlineAlertsJob.RecurringJobId];
        Assert.Equal(("40 7 * * *", RomeCalendar.TimeZone), (job.Cron, job.Options.TimeZone));
        Assert.Equal((typeof(OwnerCloseDeadlineAlertsJob), nameof(OwnerCloseDeadlineAlertsJob.ExecuteAsync)), (job.Job.Type, job.Job.Method.Name));
        manager.Verify(m => m.RemoveIfExists(OwnerCloseDeadlineAlertsJob.RecurringJobId), Times.Never);
        var concurrency = job.Job.Method.GetCustomAttribute<DisableConcurrentExecutionAttribute>();
        Assert.NotNull(concurrency);
        Assert.InRange(concurrency.TimeoutSec, 1, JobLockTimeouts.DefaultSeconds);
    }

    [Fact]
    public void Configure_TheFlagOff_DoesNotScheduleTheJob_AndRemovesTheScheduleOfAnEarlierDeploy()
    {
        var (manager, scheduled) = Manager();

        RecurringJobsRegistration.Configure(manager.Object, Flags(on: false));

        Assert.DoesNotContain(OwnerCloseDeadlineAlertsJob.RecurringJobId, scheduled.Keys);
        manager.Verify(m => m.RemoveIfExists(OwnerCloseDeadlineAlertsJob.RecurringJobId), Times.Once);
    }

    private static IFeatureFlags Flags(bool on)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts)).Returns(on);
        return flags.Object;
    }

    private static (Mock<IRecurringJobManager> Manager, Dictionary<string, (Job Job, string Cron, RecurringJobOptions Options)> Scheduled) Manager()
    {
        var scheduled = new Dictionary<string, (Job, string, RecurringJobOptions)>();
        var manager = new Mock<IRecurringJobManager>();
        manager
            .Setup(m => m.AddOrUpdate(It.IsAny<string>(), It.IsAny<Job>(), It.IsAny<string>(), It.IsAny<RecurringJobOptions>()))
            .Callback<string, Job, string, RecurringJobOptions>((id, job, cron, options) => scheduled[id] = (job, cron, options));
        return (manager, scheduled);
    }
}
