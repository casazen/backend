using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Marketing;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class CampaignViewerTests
{
    private const string PublicSite = "https://public.example.test";
    private static readonly string[] ViewerOn = [FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingCampaignViewer];

    private sealed class Rig : IAsyncDisposable
    {
        public required MarketingContentStudioTests.Seed Seed { get; init; }
        public required MarketingStudio Studio { get; init; }
        public required CampaignViewerService Viewer { get; init; }
        public required Mock<IEmailService> Email { get; init; }
        public required Mock<IBackgroundJobClient> Jobs { get; init; }
        public required Mock<IApprovalQueueService> Approvals { get; init; }
        public AppDbContext Db => Seed.Db;
        public HostScope Scope => new(Seed.OrgId);

        public ValueTask DisposeAsync() => Seed.Db.DisposeAsync();
    }

    private static async Task<Rig> RigAsync(params string[] flags)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var config = new ConfigurationBuilder().AddConfiguration(CommercialTestWorkspace.Configuration).AddInMemoryCollection(new Dictionary<string, string?> { ["App:ApiBaseUrl"] = "https://api.example" }).Build();
        var jobs = new Mock<IBackgroundJobClient>();
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job");
        var campaigns = new CampaignService(seed.Db, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance),
            new SuppressionService(seed.Db, CrmTestIndex.Create(), NullLogger<SuppressionService>.Instance), Mock.Of<IEmailService>(),
            CampaignServiceTests.Links(), jobs.Object, new TestFeatureFlags(FeatureFlags.CrmMarketing), TimeProvider.System,
            NullLogger<CampaignService>.Instance, configuration: config);
        var sites = new PublicOrgSiteUrls(new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = PublicSite })),
            Options.Create(new PublicHostOptions()), Mock.Of<IEntitlementService>());
        var studio = new MarketingStudio(seed.Db, Mock.Of<IAiProvider>(), Mock.Of<IWebSearchClient>(), sites,
            new MarketingAiQuota(seed.Db, config, TimeProvider.System), config, campaigns, TimeProvider.System, null!,
            new MarketingContentStudioTests.Flags(flags.Length == 0 ? ViewerOn : flags));
        var email = new Mock<IEmailService>();
        email.Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(EmailSendResult.Sent());
        var approvals = new Mock<IApprovalQueueService>();
        var viewer = new CampaignViewerService(seed.Db, campaigns, studio, approvals.Object, jobs.Object, email.Object, TimeProvider.System,
            NullLogger<CampaignViewerService>.Instance, configuration: config);
        return new Rig { Seed = seed, Studio = studio, Viewer = viewer, Email = email, Jobs = jobs, Approvals = approvals };
    }

    private static async Task<Campaign> CampaignAsync(Rig rig, CampaignStatus status, DateTime? scheduledAt = null)
    {
        var created = await rig.Studio.CreateStudioDraftAsync(rig.Scope, rig.Seed.Property.Id, rig.Seed.Segment.Id, "Autunno in villa",
            "Abbiamo acceso il camino e la vendemmia è finita.\n\nTi aspettiamo per un weekend lento.", null, false, "auth0|host", default);
        var campaign = await rig.Db.Campaigns.SingleAsync(c => c.Id == created.Id);
        campaign.Status = status;
        campaign.ScheduledAt = scheduledAt;
        await rig.Db.SaveChangesAsync();
        return campaign;
    }

    [Fact]
    public async Task CreateStudioDraft_DrawsTheLayoutOnce_AndStoresWhatIsApprovedAndSent()
    {
        await using var rig = await RigAsync();

        var campaign = await rig.Studio.CreateStudioDraftAsync(rig.Scope, rig.Seed.Property.Id, rig.Seed.Segment.Id, " Autunno in villa ",
            "Abbiamo acceso il camino e la vendemmia è finita.\n\nTi aspettiamo per un weekend lento.", null, true, "auth0|host", default);

        var asset = await rig.Db.MarketingAssets.SingleAsync(a => a.CampaignId == campaign.Id);
        var creative = MarketingStudio.CreativeOf(asset);
        Assert.StartsWith(MarketingEmailHtml.Marker, campaign.Body);
        Assert.Equal("Autunno in villa", campaign.Subject);
        Assert.Equal("Scopri la struttura", creative.CallToAction);
        Assert.Single(Regex.Matches(campaign.Body, $"/api/marketing/visit/{asset.Id:D}"));
        Assert.Contains("Villa Aurora", campaign.Body);
        Assert.Equal(1, asset.Revision);
        Assert.Equal(1, await rig.Db.MarketingAssetRevisions.CountAsync(r => r.AssetId == asset.Id));
    }

    [Fact]
    public async Task CreateStudioDraft_TheLabelOfTheLinkFollowsTheLanguageOfTheText()
    {
        await using var rig = await RigAsync();

        var campaign = await rig.Studio.CreateStudioDraftAsync(rig.Scope, rig.Seed.Property.Id, rig.Seed.Segment.Id, "Autumn",
            "The fireplace is on and the harvest is over.\n\nWe are waiting for you and your family for a slow weekend.", null, false, null, default);

        var asset = await rig.Db.MarketingAssets.SingleAsync(a => a.CampaignId == campaign.Id);
        Assert.Equal("Discover the property", MarketingStudio.CreativeOf(asset).CallToAction);
    }

    [Fact]
    public async Task CreateStudioDraft_ForAllTheHomes_NeedsTheFlagAndTheWholeOrg_AndLinksTheSite()
    {
        await using var off = await RigAsync();
        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => off.Studio.CreateStudioDraftAsync(off.Scope, null, off.Seed.Segment.Id,
            "Per tutti", "Il nostro autunno", null, false, null, default));
        Assert.Equal("property_not_found", refused.Code);

        await using var rig = await RigAsync([.. ViewerOn, FeatureFlags.MarketingAllHomes]);
        var narrow = new HostScope(rig.Seed.OrgId, OwnerId: "auth0|owner");
        var forbidden = await Assert.ThrowsAsync<DomainForbiddenException>(() => rig.Studio.CreateStudioDraftAsync(narrow, null, rig.Seed.Segment.Id,
            "Per tutti", "Il nostro autunno", null, false, null, default));
        Assert.Equal(MarketingScope.OrgWideOnly, forbidden.Code);

        var campaign = await rig.Studio.CreateStudioDraftAsync(rig.Scope, null, rig.Seed.Segment.Id, "Per tutti",
            "Il nostro autunno è pieno di cose da fare e ti aspettiamo nelle nostre case.", null, false, null, default);

        var asset = await rig.Db.MarketingAssets.SingleAsync(a => a.CampaignId == campaign.Id);
        Assert.Null(campaign.PropertyId);
        Assert.StartsWith(PublicSite, asset.Destination);
        Assert.Equal("Scopri le nostre case", MarketingStudio.CreativeOf(asset).CallToAction);
    }

    [Fact]
    public async Task CreateStudioDraft_ForNoHome_IsShownAsNoHomeInTheViewer_AndLinksTheSite()
    {
        await using var rig = await RigAsync([.. ViewerOn, FeatureFlags.MarketingAllHomes]);

        var campaign = await rig.Studio.CreateStudioDraftAsync(rig.Scope, null, rig.Seed.Segment.Id, "Festa del borgo",
            "Sabato si fa festa in piazza con musica e mercato.", null, false, null, default, MarketingSubjectKinds.Brand);

        var asset = await rig.Db.MarketingAssets.SingleAsync(a => a.CampaignId == campaign.Id);
        var detail = await rig.Viewer.DetailAsync(rig.Scope, campaign.Id, default);
        Assert.Equal((null, (Guid?)null, MarketingSubjectKinds.Brand), (detail.PropertyName, detail.PropertyId, detail.SubjectKind));
        Assert.StartsWith(PublicSite, asset.Destination);
        Assert.Equal("Visita il nostro sito", MarketingStudio.CreativeOf(asset).CallToAction);
    }

    [Fact]
    public async Task CampaignBodyFromText_WithTheViewer_KeepsTheLayoutAndChangesOnlyTheWords()
    {
        await using var rig = await RigAsync();
        var campaign = await CampaignAsync(rig, CampaignStatus.PendingApproval);

        var body = await rig.Studio.CampaignBodyFromTextAsync(rig.Scope, campaign.Id, "Nuove parole <per> te", default);

        Assert.StartsWith(MarketingEmailHtml.Marker, body);
        Assert.Contains("Nuove parole &lt;per&gt; te", body);
        Assert.DoesNotContain("vendemmia", body);
        Assert.Contains("Scopri la struttura", body);
    }

    [Fact]
    public void ComposeEmailBody_PutsTheFooterInsideTheLayout_AndAfterAnOlderBody()
    {
        var sender = new MarketingSender("Casa Test", null, null, null, null, null, false, false);
        var layout = MarketingEmailHtml.Render(new MarketingCreative(Body: "Ciao"), "Villa", null);

        var styled = CampaignService.ComposeEmailBody(layout, Guid.NewGuid(), "#", sender, System.Globalization.CultureInfo.GetCultureInfo("it"));
        var older = CampaignService.ComposeEmailBody("<p>Ciao</p>", Guid.NewGuid(), "#", sender, System.Globalization.CultureInfo.GetCultureInfo("it"));

        Assert.EndsWith("</div>", styled);
        Assert.True(styled.IndexOf("Casa Test", StringComparison.Ordinal) < styled.LastIndexOf("</div>", StringComparison.Ordinal));
        Assert.StartsWith("<p>Ciao</p>", older);
        Assert.Equal("<p>a</p><footer/>", MarketingEmailHtml.WithFooter("<p>a</p>", "<footer/>"));
        Assert.Equal(MarketingEmailHtml.Marker + "<div>a<footer/></div>", MarketingEmailHtml.WithFooter(MarketingEmailHtml.Marker + "<div>a</div>", "<footer/>"));
    }

    [Theory]
    [InlineData("Ti aspettiamo per un weekend nella nostra casa, con il camino acceso e tutto il tempo che vuoi.", "it")]
    [InlineData("We are waiting for you and your family: the fireplace is on and the garden is yours.", "en")]
    [InlineData("Wir freuen uns auf Sie und Ihre Familie: der Kamin ist an und der Garten gehört Ihnen.", "de")]
    [InlineData("Nous vous attendons avec votre famille dans notre maison pour un week-end calme.", "fr")]
    [InlineData("Te esperamos con tu familia en nuestra casa para un fin de semana muy tranquilo y los mejores días.", "es")]
    [InlineData("Ciao!", "en")]
    [InlineData("<p>The <strong>harvest</strong> is over and the fireplace is on for you.</p>", "en")]
    public void DetectLanguage_CountsTheWordsThatTellTheLanguagesApart(string text, string expected)
    {
        Assert.Equal(expected, MarketingContentLanguage.Detect(text, text == "Ciao!" ? "en" : "it"));
    }

    [Fact]
    public async Task Detail_OfADraft_OffersTheActionsOfADraft_AndTheReachOfToday()
    {
        await using var rig = await RigAsync();
        var campaign = await CampaignAsync(rig, CampaignStatus.Draft);

        var detail = await rig.Viewer.DetailAsync(rig.Scope, campaign.Id, default);

        Assert.Equal([CampaignActions.Edit, CampaignActions.Submit, CampaignActions.Test, CampaignActions.Duplicate, CampaignActions.Delete], detail.AllowedActions);
        Assert.Equal("Villa Aurora", detail.PropertyName);
        Assert.NotNull(detail.AssetId);
        Assert.Equal(["created"], detail.Timeline.Select(t => t.Kind));
        Assert.Null(detail.PendingItemId);
    }

    [Fact]
    public async Task Detail_OfACampaignOfAnotherProperty_IsNotFound_ForACollaborator()
    {
        await using var rig = await RigAsync([.. ViewerOn, FeatureFlags.MarketingAllHomes]);
        var orgWide = await rig.Studio.CreateStudioDraftAsync(rig.Scope, null, rig.Seed.Segment.Id, "Per tutti",
            "Il nostro autunno è pieno di cose da fare e ti aspettiamo nelle nostre case.", null, false, null, default);

        await Assert.ThrowsAsync<NotFoundException>(() => rig.Viewer.DetailAsync(new HostScope(rig.Seed.OrgId, OwnerId: "auth0|other"), orgWide.Id, default));
    }

    [Fact]
    public async Task SendTest_GoesOnlyToTheCaller_WithNoDeliveryAndNoVisitCounter()
    {
        await using var rig = await RigAsync();
        var campaign = await CampaignAsync(rig, CampaignStatus.Draft);
        var asset = await rig.Db.MarketingAssets.SingleAsync(a => a.CampaignId == campaign.Id);
        string? html = null;
        rig.Email.Setup(e => e.SendEmailAsync("host@example.com", "[Prova] Autunno in villa", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Callback<string, string, string, string?, string?>((_, _, body, _, _) => html = body)
            .ReturnsAsync(EmailSendResult.Sent());

        await rig.Viewer.SendTestAsync(rig.Scope, campaign.Id, "host@example.com", default);

        Assert.NotNull(html);
        Assert.DoesNotContain("/api/marketing/visit/", html);
        Assert.Contains(asset.Destination!, html);
        Assert.Empty(await rig.Db.CampaignDeliveries.ToListAsync());
        Assert.Equal(CampaignStatus.Draft, (await rig.Db.Campaigns.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task SendTest_ThatTheProviderRefuses_IsAnError()
    {
        await using var rig = await RigAsync();
        var campaign = await CampaignAsync(rig, CampaignStatus.Draft);
        rig.Email.Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new EmailSendResult(false, "down", IsTransient: true));

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => rig.Viewer.SendTestAsync(rig.Scope, campaign.Id, "host@example.com", default));

        Assert.Equal("campaign_test_failed", error.Code);
    }

    [Fact]
    public async Task Delete_ADraft_KeepsItsContentInTheLibrary_ASentCampaignIsNeverDeleted()
    {
        await using var rig = await RigAsync();
        var draft = await CampaignAsync(rig, CampaignStatus.Draft);

        await rig.Viewer.DeleteAsync(rig.Scope, draft.Id, default);

        Assert.Empty(await rig.Db.Campaigns.ToListAsync());
        Assert.Null((await rig.Db.MarketingAssets.SingleAsync()).CampaignId);

        var sent = await CampaignAsync(rig, CampaignStatus.Sent);
        var error = await Assert.ThrowsAsync<DomainConflictException>(() => rig.Viewer.DeleteAsync(rig.Scope, sent.Id, default));
        Assert.Equal("campaign_not_deletable", error.Code);
    }

    [Fact]
    public async Task Duplicate_IsANewDraftWithItsOwnContentAndLink()
    {
        await using var rig = await RigAsync();
        var sent = await CampaignAsync(rig, CampaignStatus.Sent);
        var original = await rig.Db.MarketingAssets.AsNoTracking().SingleAsync(a => a.CampaignId == sent.Id);

        var copyId = await rig.Viewer.DuplicateAsync(rig.Scope, sent.Id, "auth0|host", default);

        var copy = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == copyId);
        var asset = await rig.Db.MarketingAssets.AsNoTracking().SingleAsync(a => a.CampaignId == copyId);
        Assert.Equal(CampaignStatus.Draft, copy.Status);
        Assert.NotEqual(original.Id, asset.Id);
        Assert.Equal(original.ContentJson, asset.ContentJson);
        Assert.Contains($"/api/marketing/visit/{asset.Id:D}", copy.Body);
        Assert.DoesNotContain($"/api/marketing/visit/{original.Id:D}", copy.Body);
    }

    private static async Task<MarketingAsset> EditInTheStudioAsync(Rig rig, Campaign campaign)
    {
        var asset = await rig.Db.MarketingAssets.SingleAsync(a => a.CampaignId == campaign.Id);
        return await rig.Studio.UpdateContentAsync(rig.Scope, asset.Id,
            new ContentEdit("Inverno in villa", MarketingStudio.CreativeOf(asset) with { Body = "La neve sulle colline e la stufa accesa." }, asset.Revision),
            "auth0|host", default);
    }

    public static TheoryData<CampaignStatus, int> ApprovedOrScheduled => new() { { CampaignStatus.Approved, 0 }, { CampaignStatus.Scheduled, 3 } };

    [Theory]
    [MemberData(nameof(ApprovedOrScheduled))]
    public async Task UpdateContentAsync_ApprovedOrScheduledCampaign_TheCampaignSendsTheNewVersion(CampaignStatus status, int hoursAhead)
    {
        await using var rig = await RigAsync();
        var campaign = await CampaignAsync(rig, status, hoursAhead == 0 ? null : DateTime.UtcNow.AddHours(hoursAhead));
        var (scheduledAt, version) = (campaign.ScheduledAt, campaign.ScheduleVersion);

        var asset = await EditInTheStudioAsync(rig, campaign);

        var stored = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaign.Id);
        Assert.Equal((status, scheduledAt, version), (stored.Status, stored.ScheduledAt, stored.ScheduleVersion));
        Assert.Equal("Inverno in villa", stored.Subject);
        Assert.Contains("La neve sulle colline e la stufa accesa.", stored.Body);
        Assert.Contains($"/api/marketing/visit/{asset.Id:D}", stored.Body);
        Assert.Equal(2, asset.Revision);
    }

    [Theory]
    [InlineData(CampaignStatus.Sending)]
    [InlineData(CampaignStatus.Sent)]
    [InlineData(CampaignStatus.Failed)]
    public async Task UpdateContentAsync_SendingSentOrFailedCampaign_SavesTheContentAndKeepsWhatWasSent(CampaignStatus status)
    {
        await using var rig = await RigAsync();
        var campaign = await CampaignAsync(rig, status);
        campaign.SentCount = 3;
        campaign.SentAt = DateTime.UtcNow.AddDays(-1);
        rig.Db.CampaignDeliveries.Add(new CampaignDelivery
        {
            OrgId = rig.Seed.OrgId,
            CampaignId = campaign.Id,
            ProfileId = Guid.NewGuid(),
            ContactId = Guid.NewGuid(),
            Status = "Sent",
            CreatedAt = DateTime.UtcNow.AddDays(-1),
        });
        await rig.Db.SaveChangesAsync();
        var (subject, body) = (campaign.Subject, campaign.Body);

        var asset = await EditInTheStudioAsync(rig, campaign);

        var stored = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaign.Id);
        Assert.Equal((status, subject, body, 3), (stored.Status, stored.Subject, stored.Body, stored.SentCount));
        Assert.Equal("Sent", (await rig.Db.CampaignDeliveries.AsNoTracking().SingleAsync(d => d.CampaignId == campaign.Id)).Status);
        Assert.Equal((2, "Inverno in villa"), (asset.Revision, asset.Subject));
        Assert.Equal("La neve sulle colline e la stufa accesa.", MarketingStudio.CreativeOf(asset).Body);
    }

    [Fact]
    public async Task UpdateContentAsync_ScheduledSendDueWithinAMinute_KeepsTheWordsOfTheCampaign()
    {
        await using var rig = await RigAsync();
        var due = await CampaignAsync(rig, CampaignStatus.Scheduled, DateTime.UtcNow.AddSeconds(20));
        var body = due.Body;

        var asset = await EditInTheStudioAsync(rig, due);

        var stored = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == due.Id);
        Assert.Equal(("Autunno in villa", body), (stored.Subject, stored.Body));
        Assert.Equal(2, asset.Revision);
    }

    [Fact]
    public async Task UpdateContentAsync_ApprovedCampaignOfAnOrgWithoutTheCrmAddOn_KeepsTheWordsOfTheCampaign()
    {
        await using var rig = await RigAsync();
        var approved = await CampaignAsync(rig, CampaignStatus.Approved);
        var org = await rig.Db.Orgs.SingleAsync(o => o.Id == rig.Seed.OrgId);
        org.CommercialSignupJson = "{}";
        org.CommercialPaymentConfirmed = false;
        await rig.Db.SaveChangesAsync();
        var body = approved.Body;

        await EditInTheStudioAsync(rig, approved);

        var stored = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == approved.Id);
        Assert.Equal(("Autunno in villa", body), (stored.Subject, stored.Body));
    }

    [Fact]
    public async Task DuplicateAsync_SentCampaignEditedAfterApproval_CopiesTheNewWordsAndLeavesTheSentOnes()
    {
        await using var rig = await RigAsync();
        var sent = await CampaignAsync(rig, CampaignStatus.Sent);
        sent.ApprovedAt = DateTime.UtcNow.AddDays(-2);
        sent.SentAt = DateTime.UtcNow.AddDays(-1);
        await rig.Db.SaveChangesAsync();
        var sentBody = sent.Body;
        await EditInTheStudioAsync(rig, sent);

        var copyId = await rig.Viewer.DuplicateAsync(rig.Scope, sent.Id, "auth0|host", default);

        var copy = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == copyId);
        var asset = await rig.Db.MarketingAssets.AsNoTracking().SingleAsync(a => a.CampaignId == copyId);
        Assert.Equal((CampaignStatus.Draft, "Inverno in villa"), (copy.Status, copy.Subject));
        Assert.Contains("La neve sulle colline e la stufa accesa.", copy.Body);
        Assert.Contains($"/api/marketing/visit/{asset.Id:D}", copy.Body);
        var original = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == sent.Id);
        Assert.Equal(("Autunno in villa", sentBody), (original.Subject, original.Body));
        Assert.DoesNotContain("La neve sulle colline", original.Body);
    }

    [Fact]
    public async Task Unschedule_BumpsTheVersion_ButNotASendThatIsDue()
    {
        await using var rig = await RigAsync();
        var later = await CampaignAsync(rig, CampaignStatus.Scheduled, DateTime.UtcNow.AddHours(3));

        await rig.Viewer.UnscheduleAsync(rig.Scope, later.Id, default);

        var campaign = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == later.Id);
        Assert.Equal((CampaignStatus.Approved, (DateTime?)null, 1), (campaign.Status, campaign.ScheduledAt, campaign.ScheduleVersion));

        var due = await CampaignAsync(rig, CampaignStatus.Scheduled, DateTime.UtcNow.AddSeconds(20));
        var error = await Assert.ThrowsAsync<DomainConflictException>(() => rig.Viewer.UnscheduleAsync(rig.Scope, due.Id, default));
        Assert.Equal("campaign_sending", error.Code);
    }

    [Fact]
    public async Task SendNow_OfAFailedCampaign_SchedulesItAgainWithANewVersion()
    {
        await using var rig = await RigAsync();
        var failed = await CampaignAsync(rig, CampaignStatus.Failed);
        failed.LastError = CampaignSendErrors.NoRecipients;
        await rig.Db.SaveChangesAsync();
        Job? job = null;
        rig.Jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Callback<Job, IState>((j, _) => job = j).Returns("job");

        await rig.Viewer.SendNowAsync(rig.Scope, failed.Id, default);

        var campaign = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == failed.Id);
        Assert.Equal((CampaignStatus.Scheduled, (string?)null, 1), (campaign.Status, campaign.LastError, campaign.ScheduleVersion));
        Assert.NotNull(job);
        Assert.Equal((int?)1, job.Args[1]);

        var draft = await CampaignAsync(rig, CampaignStatus.Draft);
        await Assert.ThrowsAsync<DomainConflictException>(() => rig.Viewer.SendNowAsync(rig.Scope, draft.Id, default));
    }

    [Fact]
    public async Task UpdateText_OfAnOlderCampaign_MakesItAStudioContent_ThenTheStudioIsTheWayToEditIt()
    {
        await using var rig = await RigAsync();
        var older = await rig.Studio.CreatePropertyDraftAsync(rig.Scope, rig.Seed.Property.Id, rig.Seed.Segment.Id, "Vecchia",
            "<p>Testo di prima</p>", false, default);

        var assetId = await rig.Viewer.UpdateTextAsync(rig.Scope, older.Id, "Nuova", "Testo di adesso per la villa", "auth0|host", default);

        var campaign = await rig.Db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == older.Id);
        var asset = await rig.Db.MarketingAssets.AsNoTracking().SingleAsync(a => a.Id == assetId);
        Assert.NotNull(asset.ContentJson);
        Assert.StartsWith(MarketingEmailHtml.Marker, campaign.Body);
        Assert.Equal("Nuova", campaign.Subject);
        Assert.Single(Regex.Matches(campaign.Body, $"/api/marketing/visit/{asset.Id:D}"));

        var again = await Assert.ThrowsAsync<DomainConflictException>(() =>
            rig.Viewer.UpdateTextAsync(rig.Scope, older.Id, "Ancora", "Altro testo", "auth0|host", default));
        Assert.Equal("campaign_edit_in_studio", again.Code);
    }

    [Fact]
    public async Task Approve_GoesThroughTheQueue_AndWithdrawRejectsTheItemWithTheReason()
    {
        await using var rig = await RigAsync();
        var pending = await CampaignAsync(rig, CampaignStatus.PendingApproval);
        var item = new ApprovalQueueItem
        {
            OrgId = rig.Seed.OrgId,
            ItemId = pending.Id,
            ItemType = ApprovalItemTypes.Campaign,
            ContentText = "x",
            Status = ApprovalStatus.Pending,
            ExpiresAt = DateTime.UtcNow.AddDays(3),
        };
        rig.Db.ApprovalQueueItems.Add(item);
        await rig.Db.SaveChangesAsync();

        await rig.Viewer.ApproveAsync(rig.Scope, pending.Id, "auth0|host", default);
        await rig.Viewer.WithdrawAsync(rig.Scope, pending.Id, "auth0|host", "Ritirata", default);

        rig.Approvals.Verify(a => a.ApproveAsync(rig.Scope, item.Id, "auth0|host", It.IsAny<CancellationToken>()), Times.Once);
        rig.Approvals.Verify(a => a.RejectAsync(rig.Scope, item.Id, "auth0|host", "Ritirata", It.IsAny<CancellationToken>()), Times.Once);
        var detail = await rig.Viewer.DetailAsync(rig.Scope, pending.Id, default);
        Assert.Equal(item.Id, detail.PendingItemId);
        Assert.Contains(CampaignActions.Approve, detail.AllowedActions);
    }

    [Fact]
    public void Actions_FollowTheStatus()
    {
        Assert.Empty(CampaignActions.For(CampaignStatus.Sending, false, false, true));
        Assert.Equal([CampaignActions.Duplicate, CampaignActions.Test], CampaignActions.For(CampaignStatus.Sent, true, false, true));
        Assert.Contains(CampaignActions.Delete, CampaignActions.For(CampaignStatus.Failed, false, false, true));
        Assert.DoesNotContain(CampaignActions.Delete, CampaignActions.For(CampaignStatus.Failed, true, false, true));
        Assert.DoesNotContain(CampaignActions.Approve, CampaignActions.For(CampaignStatus.PendingApproval, false, true, false));
        Assert.Equal([CampaignActions.Reschedule, CampaignActions.Unschedule, CampaignActions.Test, CampaignActions.Duplicate],
            CampaignActions.For(CampaignStatus.Scheduled, false, false, true));
    }
}
