using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CampaignSendStateTests
{
    private const string Approver = "auth0|approver";

    private sealed record World(DbContextOptions<AppDbContext> Options, Guid OrgId, Guid CampaignId);

    private static async Task<World> SeedAsync(CampaignStatus status, DateTime? scheduledAt, int version = 1, int contacts = 1,
        Action<OrgEntity>? configureOrg = null, string domain = CampaignServiceTests.GuestDomain)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppDbContext(options);
        var org = CommercialTestWorkspace.Activate(new OrgEntity { Name = "Casa Test", Slug = "casa-" + Guid.NewGuid().ToString("N")[..6] }, "crm");
        configureOrg?.Invoke(org);
        var segment = new GuestSegment
        {
            OrgId = org.Id,
            Name = "Tutti",
            ConditionJson = JsonSerializer.Serialize(new Condition { Version = "1.0", Groups = [] }),
        };
        var campaign = new Campaign
        {
            OrgId = org.Id,
            SegmentId = segment.Id,
            Subject = "Offerta d'autunno",
            Body = "<p>Torna a trovarci</p>",
            Status = status,
            ScheduledAt = scheduledAt,
            ScheduleVersion = version,
            ApprovedBy = Approver,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
        };
        db.AddRange(org, segment, campaign);
        for (var i = 0; i < contacts; i++)
            CampaignServiceTests.AddContact(db, org.Id, $"ospite{i}@{domain}");
        await db.SaveChangesAsync();
        return new World(options, org.Id, campaign.Id);
    }

    private static CampaignService Service(AppDbContext db, IEmailService email, IPushNotificationService? push = null,
        IBackgroundJobClient? jobs = null, INotificationPreferenceService? preferences = null) =>
        new(
            db,
            new ConditionEvaluator(Mock.Of<ILogger<ConditionEvaluator>>()),
            new SuppressionService(db, CrmTestIndex.Create(), Mock.Of<ILogger<SuppressionService>>()),
            email,
            CampaignServiceTests.Links(),
            jobs ?? Mock.Of<IBackgroundJobClient>(),
            new TestFeatureFlags(FeatureFlags.CrmMarketing),
            TimeProvider.System,
            NullLogger<CampaignService>.Instance,
            configuration: CommercialTestWorkspace.Configuration,
            push: push,
            notificationPreferences: preferences ?? ApproverChose(NotificationChannels.MobilePush).Object);

    private static Mock<INotificationPreferenceService> ApproverChose(NotificationChannels now)
    {
        var preferences = new Mock<INotificationPreferenceService>();
        preferences.Setup(p => p.ResolveAsync(It.IsAny<NotificationEventContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NotificationEventContext context, CancellationToken _) =>
                context.OnlyUserId == Approver ? [new NotificationRecipient(Approver, "approver@example.com", now, NotificationChannels.None, null)] : []);
        return preferences;
    }

    private static Mock<IEmailService> Sender()
    {
        var email = new Mock<IEmailService>();
        email.Setup(s => s.SendCampaignEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<string?>()))
            .ReturnsAsync(EmailSendResult.Sent());
        return email;
    }

    private static async Task<Campaign> ReadAsync(World world)
    {
        await using var db = new AppDbContext(world.Options);
        return await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == world.CampaignId);
    }

    [Fact]
    public async Task SendCampaign_AJobOfAnOlderSchedule_SendsNothing()
    {
        var world = await SeedAsync(CampaignStatus.Scheduled, DateTime.UtcNow.AddMinutes(-1), version: 3);
        var email = Sender();

        await using (var db = new AppDbContext(world.Options))
            await Service(db, email.Object).SendCampaignAsync(world.CampaignId, 2, CancellationToken.None);

        email.VerifyNoOtherCalls();
        Assert.Equal(CampaignStatus.Scheduled, (await ReadAsync(world)).Status);
    }

    [Fact]
    public async Task SendCampaign_AnApprovedCampaignWithNoSchedule_IsNotSentByAStoredJob()
    {
        var world = await SeedAsync(CampaignStatus.Approved, null);
        var email = Sender();

        await using (var db = new AppDbContext(world.Options))
            await Service(db, email.Object).SendCampaignAsync(world.CampaignId);

        email.VerifyNoOtherCalls();
        Assert.Equal(CampaignStatus.Approved, (await ReadAsync(world)).Status);
    }

    [Fact]
    public async Task SendCampaign_WithRecipients_IsSent_AndKeepsTheAudienceOfTheSend()
    {
        var world = await SeedAsync(CampaignStatus.Scheduled, DateTime.UtcNow.AddMinutes(-1), contacts: 2);
        var email = Sender();

        await using (var db = new AppDbContext(world.Options))
            await Service(db, email.Object).SendCampaignAsync(world.CampaignId, 1, CancellationToken.None);

        var campaign = await ReadAsync(world);
        Assert.Equal((CampaignStatus.Sent, 2, 0, (string?)null), (campaign.Status, campaign.SentCount, campaign.ErrorCount, campaign.LastError));
        var snapshot = CampaignViewerService.SnapshotOf(campaign);
        Assert.NotNull(snapshot);
        Assert.Equal((2, 0, 0, 0), (snapshot.Sent, snapshot.Failed, snapshot.Suppressed, snapshot.Skipped));
        Assert.Equal(2, snapshot.Reachable);
    }

    [Fact]
    public async Task SendCampaign_WithNobodyToReach_EndsFailed_NeverSent_AndTellsTheApprover()
    {
        var world = await SeedAsync(CampaignStatus.Scheduled, DateTime.UtcNow.AddMinutes(-1), contacts: 0);
        var email = Sender();
        var push = new Mock<IPushNotificationService>();
        push.Setup(p => p.Enqueue(It.IsAny<string>(), It.IsAny<PushAudience>(), It.IsAny<PushNotificationPayload>())).Returns(true);

        await using (var db = new AppDbContext(world.Options))
            await Service(db, email.Object, push.Object).SendCampaignAsync(world.CampaignId, 1, CancellationToken.None);

        email.VerifyNoOtherCalls();
        var campaign = await ReadAsync(world);
        Assert.Equal((CampaignStatus.Failed, CampaignSendErrors.NoRecipients), (campaign.Status, campaign.LastError));
        Assert.Null(campaign.SentAt);
        Assert.Equal(0, CampaignViewerService.SnapshotOf(campaign)!.Reachable);
        push.Verify(p => p.Enqueue(
            It.Is<string>(k => k.StartsWith("campaign-failed:")),
            It.Is<PushAudience>(a => a.Kind == PushAudienceKind.User && a.Id == world.OrgId && a.UserId == Approver),
            It.Is<PushNotificationPayload>(n => n.Type == PushTypes.CampaignFailed && n.Route == PushRoutes.Approvals() && n.Body.Contains("Offerta d'autunno"))),
            Times.Once);
    }

    [Fact]
    public async Task SendCampaign_WithNobodyToReach_TellsTheApprover_OnlyThroughTheChannelTheyChose()
    {
        var world = await SeedAsync(CampaignStatus.Scheduled, DateTime.UtcNow.AddMinutes(-1), contacts: 0);
        var push = new Mock<IPushNotificationService>();
        var preferences = ApproverChose(NotificationChannels.CounterOnly);

        await using (var db = new AppDbContext(world.Options))
            await Service(db, Sender().Object, push.Object, preferences: preferences.Object).SendCampaignAsync(world.CampaignId, 1, CancellationToken.None);

        Assert.Equal(CampaignStatus.Failed, (await ReadAsync(world)).Status);
        preferences.Verify(p => p.ResolveAsync(
            It.Is<NotificationEventContext>(c => c.OrgId == world.OrgId && c.EventType == NotificationEventType.AiDraftToApprove && c.OnlyUserId == Approver
                && c.RequiredPermission!.PermissionKey == Casazen.Core.Authorization.HostPermissions.Marketing),
            It.IsAny<CancellationToken>()), Times.Once);
        push.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SendCampaign_ToTestAddressesOnly_EndsFailed_WithTheReasonsOfTheBreakdown()
    {
        var world = await SeedAsync(CampaignStatus.Scheduled, DateTime.UtcNow.AddMinutes(-1), contacts: 3, domain: "example.com");
        var email = Sender();

        await using (var db = new AppDbContext(world.Options))
            await Service(db, email.Object).SendCampaignAsync(world.CampaignId, 1, CancellationToken.None);

        email.VerifyNoOtherCalls();
        var campaign = await ReadAsync(world);
        Assert.Equal((CampaignStatus.Failed, CampaignSendErrors.NoRecipients), (campaign.Status, campaign.LastError));
        var snapshot = CampaignViewerService.SnapshotOf(campaign)!;
        Assert.Equal((3, 0), (snapshot.Matching, snapshot.Reachable));
        Assert.Equal(new Dictionary<string, int> { [CrmContactRules.ReasonTestAddress] = 3 }, snapshot.Reasons);
    }

    [Fact]
    public async Task SendCampaign_WhenTheOrgLostTheCrmAddOn_EndsFailedWithTheReason()
    {
        var world = await SeedAsync(CampaignStatus.Scheduled, DateTime.UtcNow.AddMinutes(-1), configureOrg: org =>
        {
            org.CommercialSignupJson = "{}";
            org.CommercialPaymentConfirmed = false;
        });
        var email = Sender();

        await using (var db = new AppDbContext(world.Options))
            await Service(db, email.Object).SendCampaignAsync(world.CampaignId, 1, CancellationToken.None);

        email.VerifyNoOtherCalls();
        var campaign = await ReadAsync(world);
        Assert.Equal((CampaignStatus.Failed, CampaignSendErrors.CrmUnavailable), (campaign.Status, campaign.LastError));
    }

    [Fact]
    public async Task SendCampaign_InterruptedWhileSending_IsResumedByTheSameSchedule()
    {
        var world = await SeedAsync(CampaignStatus.Sending, DateTime.UtcNow.AddMinutes(-5));
        var email = Sender();

        await using (var db = new AppDbContext(world.Options))
            await Service(db, email.Object).SendCampaignAsync(world.CampaignId, 1, CancellationToken.None);

        Assert.Equal(CampaignStatus.Sent, (await ReadAsync(world)).Status);
    }

    [Theory]
    [InlineData(CampaignStatus.Scheduled, 1, CampaignStatus.Failed)]
    [InlineData(CampaignStatus.Sending, 1, CampaignStatus.Failed)]
    [InlineData(CampaignStatus.Sent, 1, CampaignStatus.Sent)]
    [InlineData(CampaignStatus.Scheduled, 0, CampaignStatus.Scheduled)]
    public async Task FailSend_MarksOnlyTheScheduleThatRan(CampaignStatus status, int jobVersion, CampaignStatus expected)
    {
        var world = await SeedAsync(status, DateTime.UtcNow.AddMinutes(-1));

        await using (var db = new AppDbContext(world.Options))
            await Service(db, Sender().Object).FailSendAsync(world.CampaignId, jobVersion, CampaignSendErrors.SendFailed, CancellationToken.None);

        var campaign = await ReadAsync(world);
        Assert.Equal(expected, campaign.Status);
        Assert.Equal(expected == CampaignStatus.Failed ? CampaignSendErrors.SendFailed : null, campaign.LastError);
    }

    [Fact]
    public async Task Schedule_BumpsTheVersion_AndTheJobCarriesIt()
    {
        var world = await SeedAsync(CampaignStatus.Approved, null, version: 4);
        var jobs = new Mock<IBackgroundJobClient>();
        Job? created = null;
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Callback<Job, IState>((job, _) => created = job).Returns("job");

        await using (var db = new AppDbContext(world.Options))
            await Service(db, Sender().Object, jobs: jobs.Object).ScheduleAsync(world.CampaignId, DateTime.UtcNow.AddHours(2), world.OrgId);

        Assert.Equal(5, (await ReadAsync(world)).ScheduleVersion);
        Assert.NotNull(created);
        Assert.Equal(typeof(CampaignSendJob), created.Type);
        Assert.Equal([world.CampaignId, (int?)5, 0, CancellationToken.None], created.Args);
    }

    [Fact]
    public async Task ReturnToDraft_BumpsTheVersion_SoTheJobOfTheOldScheduleFindsNothing()
    {
        var world = await SeedAsync(CampaignStatus.Scheduled, DateTime.UtcNow.AddHours(1), version: 2);

        await using (var db = new AppDbContext(world.Options))
            await Service(db, Sender().Object).ReturnToDraftAsync(world.CampaignId, world.OrgId);

        var campaign = await ReadAsync(world);
        Assert.Equal((CampaignStatus.Draft, 3, (string?)null, (DateTime?)null), (campaign.Status, campaign.ScheduleVersion, campaign.ApprovedBy, campaign.ApprovedAt));
    }

    [Fact]
    public async Task SendJob_AfterTheLastAttempt_MarksTheCampaignFailed()
    {
        var service = new Mock<ICampaignService>();
        var id = Guid.NewGuid();
        service.Setup(s => s.SendCampaignAsync(id, 7, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("provider"));
        var jobs = new Mock<IBackgroundJobClient>();

        await new CampaignSendJob(service.Object, jobs.Object, NullLogger<CampaignSendJob>.Instance)
            .SendCampaignAsync(id, 7, CampaignSendJob.MaxAttempts - 1, CancellationToken.None);

        service.Verify(s => s.FailSendAsync(id, 7, CampaignSendErrors.SendFailed, It.IsAny<CancellationToken>()), Times.Once);
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Never);
    }

    [Fact]
    public async Task SendJob_BeforeTheLastAttempt_IsRetriedLater_WithTheSameSchedule()
    {
        var service = new Mock<ICampaignService>();
        var id = Guid.NewGuid();
        service.Setup(s => s.SendCampaignAsync(id, 7, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("provider"));
        var jobs = new Mock<IBackgroundJobClient>();
        Job? retry = null;
        IState? state = null;
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Callback<Job, IState>((job, s) => (retry, state) = (job, s)).Returns("job");

        await new CampaignSendJob(service.Object, jobs.Object, NullLogger<CampaignSendJob>.Instance).SendCampaignAsync(id, 7, 0, CancellationToken.None);

        service.Verify(s => s.FailSendAsync(It.IsAny<Guid>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.NotNull(retry);
        Assert.Equal([id, (int?)7, 1, CancellationToken.None], retry.Args);
        Assert.IsType<ScheduledState>(state);
    }

    [Fact]
    public async Task SendJob_StoredBeforeTheVersions_SendsWithoutTheCheck()
    {
        var service = new Mock<ICampaignService>();
        var id = Guid.NewGuid();

        await new CampaignSendJob(service.Object, Mock.Of<IBackgroundJobClient>(), NullLogger<CampaignSendJob>.Instance).SendCampaignAsync(id);

        service.Verify(s => s.SendCampaignAsync(id, null, It.IsAny<CancellationToken>()), Times.Once);
    }
}
