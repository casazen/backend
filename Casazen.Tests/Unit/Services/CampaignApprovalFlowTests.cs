using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Casazen.Infrastructure.Services.ApprovalActions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// E05/F04/US01/T02 (NF-68, NF-24): a campaign goes through the approval queue and comes out approved. Before this task no production code ever set
/// <c>CampaignStatus.Approved</c>, so approving the item of a campaign in the queue never approved the campaign and <c>ScheduleAsync</c> could never be called. The real
/// campaign service, the real queue and the real action over EF InMemory.
/// </summary>
public class CampaignApprovalFlowTests : IDisposable
{
    private readonly ApprovalQueueRig _rig = new();
    private readonly Mock<IBackgroundJobClient> _hangfire = new();
    private readonly TestFeatureFlags _flags = new(FeatureFlags.CrmMarketing);
    private ApprovalOriginActionRegistry _registry = null!;
    private Guid _segmentId;

    public void Dispose() => _rig.Dispose();

    private async Task<(CampaignService Campaigns, ApprovalQueueService Queue)> BuildAsync()
    {
        await _rig.SeedAsync();
        CommercialTestWorkspace.Activate(await _rig.Db.Orgs.SingleAsync(o => o.Id == _rig.OrgId), "crm");
        _segmentId = Guid.NewGuid();
        _rig.Db.GuestSegments.Add(new GuestSegment
        {
            Id = _segmentId,
            OrgId = _rig.OrgId,
            Name = "Tutti",
            ConditionJson = JsonSerializer.Serialize(new Condition { Version = "1.0", Groups = new List<ConditionGroup>() }),
        });
        await _rig.Db.SaveChangesAsync();

        CampaignService? campaigns = null;
        _registry = new ApprovalOriginActionRegistry(() => [new CampaignApprovalAction(campaigns!, _flags, NullLogger<CampaignApprovalAction>.Instance)]);
        var queue = _rig.Service(_registry);
        campaigns = new CampaignService(
            _rig.Db,
            new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance),
            new SuppressionService(_rig.Db, CrmTestIndex.Create(), NullLogger<SuppressionService>.Instance),
            Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
            new MarketingUnsubscribeLinks(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [MarketingUnsubscribeLinks.SecretVariable] = "test-signed-link-secret-0123456789abcdef",
                    ["App:ApiBaseUrl"] = "https://api.casazen.test",
                }).Build(),
                new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = "https://app.casazen.test" })),
                TimeProvider.System,
                CrmTestIndex.Create()),
            _hangfire.Object,
            _flags,
            _rig.Clock,
            NullLogger<CampaignService>.Instance,
            queue, configuration: CommercialTestWorkspace.Configuration);
        return (campaigns, queue);
    }

    [Fact]
    public async Task ACampaignSubmittedToTheQueue_IsApprovedByApprovingItsItem_AndCanThenBeScheduled()
    {
        var (campaigns, queue) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);

        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);

        var item = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();
        Assert.Equal((ApprovalItemTypes.Campaign, draft.Id), (item.ItemType, item.ItemId));
        Assert.Equal(ApprovalQueueRules.CampaignTextOf("Oggetto", "<p>Testo</p>"), item.ContentText);
        Assert.Equal((ApprovalOriginActions.ApproveCampaign, ApprovalOriginActionStatus.Pending), (item.OriginAction, item.OriginActionStatus));
        Assert.Equal(CampaignStatus.PendingApproval, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
        Assert.Single(await _rig.Db.InAppNotifications.AsNoTracking().ToListAsync(), n => n.UserId == ApprovalQueueRig.Owner);
        Assert.NotNull(item.ActivityId);
        var notYet = await Assert.ThrowsAsync<DomainRuleException>(() => campaigns.ScheduleAsync(draft.Id, ApprovalQueueRig.Noon.AddDays(1), _rig.OrgId));
        Assert.Equal("campaign_not_approved", notYet.Code);

        await queue.EditAsync(_rig.OrgWide, item.Id, "Oggetto corretto\n\n<p>Testo corretto</p>", ApprovalQueueRig.Owner);
        var decision = await queue.ApproveAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner);

        Assert.Equal("Approved", decision.ActionState);
        var approved = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal(CampaignStatus.Approved, approved.Status);
        Assert.Equal(("Oggetto corretto", "<p>Testo corretto</p>"), (approved.Subject, approved.Body));

        var at = ApprovalQueueRig.Noon.AddDays(3);
        await campaigns.ScheduleAsync(draft.Id, at, _rig.OrgId);
        var scheduled = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal((CampaignStatus.Scheduled, at), (scheduled.Status, scheduled.ScheduledAt));
    }

    [Fact]
    public async Task ApprovingACampaign_WithTheModuleOff_FailsWithItsCode_AndTheItemStaysPending()
    {
        var (campaigns, queue) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        (await _rig.Db.Campaigns.SingleAsync()).ScheduledAt = ApprovalQueueRig.Noon.AddDays(2);
        await _rig.Db.SaveChangesAsync();
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        var item = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();
        _flags.Set(FeatureFlags.CrmMarketing, false);

        var failure = await Assert.ThrowsAsync<DomainConflictException>(() => queue.ApproveAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner));

        Assert.Equal("approval_origin_action_failed", failure.Code);
        Assert.Equal("crm_marketing_disabled", failure.Extensions["originActionError"]);
        Assert.Equal(CampaignApprovalAction.ModuleOffCode, failure.Extensions["originActionError"]);
        var stored = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();
        Assert.Equal((ApprovalStatus.Pending, ApprovalOriginActionStatus.Failed, "crm_marketing_disabled"), (stored.Status, stored.OriginActionStatus, stored.OriginActionError));
        Assert.Equal(CampaignStatus.PendingApproval, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
        _hangfire.Verify(j => j.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Never);

        _flags.Set(FeatureFlags.CrmMarketing, true);
        var decision = await queue.ApproveAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner);

        Assert.Equal("Scheduled", decision.ActionState);
        Assert.Equal(CampaignStatus.Scheduled, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ACampaignWithATime_IsApprovedAndScheduledByTheApproval()
    {
        var (campaigns, queue) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        var at = ApprovalQueueRig.Noon.AddDays(2);
        (await _rig.Db.Campaigns.SingleAsync()).ScheduledAt = at;
        await _rig.Db.SaveChangesAsync();
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        var item = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();

        var decision = await queue.ApproveAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner);

        Assert.Equal("Scheduled", decision.ActionState);
        var scheduled = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal((CampaignStatus.Scheduled, at), (scheduled.Status, scheduled.ScheduledAt));
        Assert.Equal(ApprovalStatus.Approved, (await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync()).Status);
        _hangfire.Verify(j => j.Create(It.Is<Hangfire.Common.Job>(job => job.Type == typeof(CampaignSendJob)), It.IsAny<Hangfire.States.IState>()), Times.Once);
    }

    [Fact]
    public async Task ACampaignWhoseTimePassedWhileItWaited_IsApprovedAndNotScheduled()
    {
        var (campaigns, queue) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        (await _rig.Db.Campaigns.SingleAsync()).ScheduledAt = ApprovalQueueRig.Noon.AddHours(1);
        await _rig.Db.SaveChangesAsync();
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        var item = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();
        _rig.Clock.Advance(TimeSpan.FromHours(5));

        var decision = await queue.ApproveAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner);

        Assert.Equal("Approved", decision.ActionState);
        var approved = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal(CampaignStatus.Approved, approved.Status);
        Assert.Null(approved.ScheduledAt);
        _hangfire.Verify(j => j.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()), Times.Never);
    }

    [Fact]
    public async Task ARejection_ReturnsTheCampaignToADraft_ThatCanBeSubmittedAgain()
    {
        var (campaigns, queue) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        var first = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();

        await queue.RejectAsync(_rig.OrgWide, first.Id, ApprovalQueueRig.Owner, "Troppo promozionale");

        Assert.Equal(CampaignStatus.Draft, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
        _rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        var items = await _rig.Db.ApprovalQueueItems.AsNoTracking().OrderBy(i => i.CreatedAt).ToListAsync();
        Assert.Equal(2, items.Count);
        Assert.Equal(
            [ApprovalStatus.Rejected, ApprovalStatus.Pending],
            items.Select(i => i.Status));
        Assert.Equal("Troppo promozionale", items[0].RejectionReason);
    }

    [Fact]
    public async Task ARetryAfterTheCampaignWasApproved_FindsTheWorkDone_AndTheLastEditIsTheOneThatGoesOut()
    {
        var (campaigns, queue) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        var item = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();

        var firstCall = await campaigns.MarkApprovedAsync(draft.Id, _rig.OrgId, "Un altro oggetto", "<p>Un altro testo</p>");
        Assert.Equal(CampaignStatus.Approved, firstCall.Status);

        await queue.EditAsync(_rig.OrgWide, item.Id, "Ancora un altro\n\n<p>Ancora</p>", ApprovalQueueRig.Owner);
        var decision = await queue.ApproveAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner);

        Assert.Equal("Approved", decision.ActionState);
        var approved = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal((CampaignStatus.Approved, "Ancora un altro", "<p>Ancora</p>"), (approved.Status, approved.Subject, approved.Body));

        var noEdit = await campaigns.MarkApprovedAsync(draft.Id, _rig.OrgId, null, null);
        Assert.Equal(("Ancora un altro", "<p>Ancora</p>"), (noEdit.Subject, noEdit.Body));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectionAfterAPartialApproval_ReturnsTheCampaignToADraft_WithNoTime(bool scheduled)
    {
        var (campaigns, queue) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        var at = ApprovalQueueRig.Noon.AddDays(2);
        (await _rig.Db.Campaigns.SingleAsync()).ScheduledAt = at;
        await _rig.Db.SaveChangesAsync();
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        var item = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();
        await campaigns.MarkApprovedAsync(draft.Id, _rig.OrgId, null, null);
        if (scheduled)
            await campaigns.ScheduleAsync(draft.Id, at, _rig.OrgId);

        await queue.RejectAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner, "Non va inviata");

        var campaign = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal((CampaignStatus.Draft, (DateTime?)null), (campaign.Status, campaign.ScheduledAt));
        Assert.Equal(ApprovalStatus.Rejected, (await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync()).Status);
        var notApproved = await Assert.ThrowsAsync<DomainRuleException>(() => campaigns.ScheduleAsync(draft.Id, at, _rig.OrgId));
        Assert.Equal("campaign_not_approved", notApproved.Code);
        await campaigns.SendCampaignAsync(draft.Id);
        var afterTheJob = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal((CampaignStatus.Draft, (DateTime?)null), (afterTheJob.Status, afterTheJob.SentAt));
    }

    [Fact]
    public async Task MarkApproved_ADraftOrACampaignOfAnotherOrg_IsRefused_AndTheEditsComeTogether()
    {
        var (campaigns, _) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);

        var notPending = await Assert.ThrowsAsync<DomainConflictException>(() => campaigns.MarkApprovedAsync(draft.Id, _rig.OrgId, null, null));
        var otherOrg = await Assert.ThrowsAsync<DomainRuleException>(() => campaigns.MarkApprovedAsync(draft.Id, Guid.NewGuid(), null, null));
        await Assert.ThrowsAsync<ArgumentException>(() => campaigns.MarkApprovedAsync(draft.Id, _rig.OrgId, "Solo l'oggetto", null));

        Assert.Equal("campaign_not_pending_approval", notPending.Code);
        Assert.Equal("campaign_not_found", otherOrg.Code);
        Assert.Equal(CampaignStatus.Draft, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ReturnToDraft_OnlyAffectsACampaignThatWaitedOrWasApprovedHalfway()
    {
        var (campaigns, _) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        await campaigns.MarkApprovedAsync(draft.Id, _rig.OrgId, null, null);

        await campaigns.ReturnToDraftAsync(draft.Id, Guid.NewGuid());
        await campaigns.ReturnToDraftAsync(Guid.NewGuid(), _rig.OrgId);
        Assert.Equal(CampaignStatus.Approved, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);

        await campaigns.ReturnToDraftAsync(draft.Id, _rig.OrgId);
        Assert.Equal(CampaignStatus.Draft, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
        await campaigns.ReturnToDraftAsync(draft.Id, _rig.OrgId);
        Assert.Equal(CampaignStatus.Draft, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
        (await _rig.Db.Campaigns.SingleAsync()).Status = CampaignStatus.Sent;
        await _rig.Db.SaveChangesAsync();
        await campaigns.ReturnToDraftAsync(draft.Id, _rig.OrgId);
        Assert.Equal(CampaignStatus.Sent, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ACampaignWhoseItemExpired_IsADraftAgain_ThatCanBeSubmittedAgain()
    {
        var (campaigns, _) = await BuildAsync();
        var draft = await campaigns.CreateDraftAsync(_rig.OrgId, _segmentId, "Oggetto", "<p>Testo</p>", false);
        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);
        _rig.Clock.Advance(TimeSpan.FromDays(8));

        await new ApprovalExpirationJob(_rig.Db, _rig.Clock, NullLogger<ApprovalExpirationJob>.Instance, _rig.Activities(), _registry).ProcessExpirationsAsync();

        Assert.Equal(ApprovalStatus.Expired, (await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(CampaignStatus.Draft, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
        Assert.NotNull((await _rig.Db.InternalActivities.AsNoTracking().SingleAsync()).CompletedAt);

        await campaigns.SubmitForApprovalAsync(draft.Id, _rig.OrgId);

        var items = await _rig.Db.ApprovalQueueItems.AsNoTracking().OrderBy(i => i.CreatedAt).ToListAsync();
        Assert.Equal([ApprovalStatus.Expired, ApprovalStatus.Pending], items.Select(i => i.Status));
        Assert.Equal(CampaignStatus.PendingApproval, (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
    }
    private MarketingStudio StudioOver(CampaignService campaigns, ApprovalQueueService queue)
    {
        var config = new ConfigurationBuilder().AddConfiguration(CommercialTestWorkspace.Configuration).AddInMemoryCollection(new Dictionary<string, string?> { ["App:ApiBaseUrl"] = "https://api.casazen.test" }).Build();
        return new MarketingStudio(_rig.Db, Mock.Of<IAiProvider>(), Mock.Of<IWebSearchClient>(), null!, new MarketingAiQuota(_rig.Db, config, TimeProvider.System),
            config, campaigns, _rig.Clock, null!, new TestFeatureFlags(FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio), approvals: queue);
    }

    private static readonly Casazen.Core.Marketing.MarketingCreative Autumn = new(
        Headline: "Torna sul lago", Preheader: "Un weekend lento", Body: "Ciao,\n\nabbiamo acceso il camino.", CallToAction: "Scopri le date");

    // A studio e-mail drafted and submitted as the wizard does: the campaign body is the studio's rendering and the item holds it.
    private async Task<(MarketingStudio Studio, MarketingAsset Asset, ApprovalQueueItem Item, ApprovalQueueService Queue)> SubmittedStudioEmailAsync()
    {
        var (campaigns, queue) = await BuildAsync();
        var studio = StudioOver(campaigns, queue);
        var asset = new MarketingAsset
        {
            OrgId = _rig.OrgId,
            PropertyId = _rig.PropertyA.Id,
            SegmentId = _segmentId,
            Channel = "email",
            Subject = "Autunno sul lago",
            Body = Autumn.Body,
            ContentJson = JsonSerializer.Serialize(Autumn, MarketingStudio.Json),
            Destination = "https://villa.example.org",
        };
        _rig.Db.MarketingAssets.Add(asset);
        _rig.Db.MarketingAssetRevisions.Add(MarketingStudio.NewRevision(asset, MarketingStudio.RevisionSources.Generated, null, null, ApprovalQueueRig.Noon));
        await _rig.Db.SaveChangesAsync();
        var campaignId = await studio.DraftAsync(_rig.OrgWide, asset.Id, null, default);
        await campaigns.SubmitForApprovalAsync(campaignId, _rig.OrgId);
        return (studio, asset, await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync(), queue);
    }

    [Fact]
    public async Task ContentOfACampaignInApproval_BecomesTheEditOfItsPendingItem_AndTheCampaignFollows()
    {
        var (studio, asset, item, _) = await SubmittedStudioEmailAsync();

        await studio.UpdateContentAsync(_rig.OrgWide, asset.Id, new ContentEdit("Autunno sul lago, ancora", Autumn with { Headline = "Il camino è acceso" }),
            ApprovalQueueRig.Owner, default);

        var campaign = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        var edited = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();
        Assert.Equal(CampaignStatus.PendingApproval, campaign.Status);
        Assert.Equal("Autunno sul lago, ancora", campaign.Subject);
        Assert.Contains(System.Net.WebUtility.HtmlEncode("Il camino è acceso"), campaign.Body);
        Assert.Equal(ApprovalQueueRules.CampaignTextOf(campaign.Subject, campaign.Body), edited.EditedContentText);
        Assert.Equal(ApprovalQueueRig.Owner, edited.EditedByUserId);
        Assert.Equal(item.ContentText, edited.ContentText);
        Assert.Equal(2, asset.Revision);
    }

    [Fact]
    public async Task RestoringTheOriginalVersionInTheStudio_ClearsTheEditOfTheItem()
    {
        var (studio, asset, item, _) = await SubmittedStudioEmailAsync();
        await studio.UpdateContentAsync(_rig.OrgWide, asset.Id, new ContentEdit("Altro oggetto", Autumn), ApprovalQueueRig.Owner, default);
        Assert.NotNull((await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync()).EditedContentText);

        await studio.RestoreAsync(_rig.OrgWide, asset.Id, 1, ApprovalQueueRig.Manager, default);

        var restored = await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync();
        Assert.Null(restored.EditedContentText);
        Assert.Null(restored.EditedByUserId);
        var campaign = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal(item.ContentText, ApprovalQueueRules.CampaignTextOf(campaign.Subject, campaign.Body));
    }

    [Fact]
    public async Task ApprovingAfterAStudioEdit_AppliesTheRenderedStudioVersion()
    {
        var (studio, asset, item, queue) = await SubmittedStudioEmailAsync();
        await studio.UpdateContentAsync(_rig.OrgWide, asset.Id, new ContentEdit("Oggetto dello studio", Autumn with { Body = "Testo nuovo dello studio." }),
            ApprovalQueueRig.Owner, default);
        var rendered = (await _rig.Db.Campaigns.AsNoTracking().SingleAsync()).Body;

        await queue.ApproveAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner);

        var approved = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal(CampaignStatus.Approved, approved.Status);
        Assert.Equal(("Oggetto dello studio", rendered), (approved.Subject, approved.Body));
        Assert.Contains("Testo nuovo dello studio.", approved.Body);

        await studio.UpdateContentAsync(_rig.OrgWide, asset.Id, new ContentEdit("Dopo l'approvazione", Autumn with { Body = "Ultima versione." }),
            ApprovalQueueRig.Owner, default);

        var followed = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal((CampaignStatus.Approved, "Dopo l'approvazione"), (followed.Status, followed.Subject));
        Assert.Contains("Ultima versione.", followed.Body);
        Assert.Equal(ApprovalStatus.Approved, (await _rig.Db.ApprovalQueueItems.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task RejectingAfterAStudioEdit_LeavesADraftWithTheStudioVersion()
    {
        var (studio, asset, item, queue) = await SubmittedStudioEmailAsync();
        await studio.UpdateContentAsync(_rig.OrgWide, asset.Id, new ContentEdit("Oggetto dello studio", Autumn with { Body = "Testo nuovo dello studio." }),
            ApprovalQueueRig.Owner, default);

        await queue.RejectAsync(_rig.OrgWide, item.Id, ApprovalQueueRig.Owner, "Da rivedere");

        var draft = await _rig.Db.Campaigns.AsNoTracking().SingleAsync();
        Assert.Equal(CampaignStatus.Draft, draft.Status);
        Assert.Equal("Oggetto dello studio", draft.Subject);
        Assert.Contains("Testo nuovo dello studio.", draft.Body);
    }
}
