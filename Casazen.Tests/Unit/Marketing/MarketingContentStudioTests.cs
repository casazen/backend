using System.Reflection;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Marketing;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingContentStudioTests
{
    private const string Photo1 = "https://cdn.example.org/villa/1.jpg";
    private const string Photo2 = "https://cdn.example.org/villa/2.jpg";

    internal sealed class Flags(params string[] enabled) : IFeatureFlags
    {
        public bool IsEnabled(string flag) => enabled.Contains(flag);
    }

    internal sealed record Seed(AppDbContext Db, Guid OrgId, Property Property, GuestSegment Segment);

    internal static async Task<Seed> SeedAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        var org = CommercialTestWorkspace.Activate(new OrgEntity { Name = "Host", Slug = "host-" + Guid.NewGuid().ToString("N")[..6] }, "crm");
        var property = new Property { OrgId = org.Id, OwnerId = "host", Name = "Villa Aurora", City = "Lucca", Country = "IT", PhotoUrls = [Photo1, Photo2, "http://insecure.example.org/3.jpg"] };
        var segment = new GuestSegment { OrgId = org.Id, Name = "Ospiti fedeli", ConditionJson = "{}" };
        db.AddRange(org, property, segment, new MarketingStudioSettings
        {
            OrgId = org.Id,
            Voice = "Caldo e diretto",
            PropertyUrlsJson = JsonSerializer.Serialize(new Dictionary<Guid, string> { [property.Id] = "https://villa.example.org" })
        });
        await db.SaveChangesAsync();
        return new Seed(db, org.Id, property, segment);
    }

    internal static MarketingStudio Studio(AppDbContext db, IAiProvider ai, params string[] flags) => Studio(db, ai, null, flags);

    internal static MarketingStudio Studio(AppDbContext db, IAiProvider ai, IApprovalQueueService? approvals, params string[] flags)
    {
        var config = new ConfigurationBuilder().AddConfiguration(CommercialTestWorkspace.Configuration).AddInMemoryCollection(new Dictionary<string, string?> { ["App:ApiBaseUrl"] = "https://api.example" }).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(db, Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        return new MarketingStudio(db, ai, Mock.Of<IWebSearchClient>(), null!, new MarketingAiQuota(db, config, TimeProvider.System), config, campaigns,
            TimeProvider.System, null!, new Flags(flags), approvals: approvals);
    }

    internal static Mock<IAiProvider> Ai(params string[] answers)
    {
        var provider = new Mock<IAiProvider>();
        var queue = new Queue<string>(answers);
        provider.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new AiGenerationResult(queue.Dequeue(), 1, 1, AiModelTier.Standard, false));
        return provider;
    }

    private const string InstagramCopy = """
        {"subject":"Autunno in villa","headline":"Ottobre tra le colline","body":"Vendemmia, camino acceso e cene lente.","callToAction":"Prenota il tuo weekend",
         "hashtags":["#Lucca","toscana life","Lucca"],"keywords":"","audience":"","budget":""}
        """;

    private const string EmailCopy = """
        {"subject":"Il tuo autunno a Lucca","headline":"Torna a casa, in Toscana","preheader":"Un weekend lento ti aspetta","body":"Ciao!\n\nAbbiamo acceso il camino.",
         "callToAction":"Scopri le date","hashtags":"","keywords":"","audience":"","budget":""}
        """;

    [Fact]
    public void CaptionJoinsTheVisiblePartsAsTheNetworkShowsThem()
    {
        var creative = new MarketingCreative(Headline: "Titolo", Body: "Testo", CallToAction: "Prenota", Hashtags: ["Lucca", "Toscana"]);
        Assert.Equal("Titolo\n\nTesto\n\nPrenota\n\n#Lucca #Toscana", MarketingChannelRules.Caption(creative));
    }

    [Theory]
    [InlineData("instagram", 31, 0, "marketing_hashtags_invalid")]
    [InlineData("instagram", 3, 2300, "marketing_body_too_long")]
    [InlineData("linkedin", 11, 0, "marketing_hashtags_invalid")]
    [InlineData("email", 1, 0, "marketing_hashtags_invalid")]
    [InlineData("facebook", 10, 0, null)]
    public void ChannelRulesFollowTheLimitsOfEachNetwork(string channel, int hashtags, int extraBody, string? expected)
    {
        var creative = MarketingChannelRules.Normalize(new MarketingCreative(
            Body: "Weekend in villa" + new string('a', extraBody),
            Hashtags: Enumerable.Range(0, hashtags).Select(i => "tag" + i).ToList()));
        Assert.Equal(expected, MarketingChannelRules.Validate(channel, "Titolo", creative, _ => true));
    }

    [Fact]
    public void ChannelRulesRefuseForeignPhotosAndEmailOnlyFieldsOnSocial()
    {
        var foreign = new MarketingCreative(Body: "Testo", MediaUrls: ["https://tracker.example.com/p.gif"]);
        Assert.Equal("marketing_media_invalid", MarketingChannelRules.Validate("instagram", "Titolo", foreign, url => url == Photo1));
        Assert.Equal("marketing_email_fields_invalid",
            MarketingChannelRules.Validate("facebook", "Titolo", new MarketingCreative(Body: "Testo", Preheader: "Solo e-mail"), _ => true));
        Assert.Equal("marketing_subject_invalid", MarketingChannelRules.Validate("email", "Riga\nspezzata", new MarketingCreative(Body: "Testo"), _ => true));
        Assert.Equal("toscanalife", MarketingChannelRules.NormalizeHashtag("#toscana life!"));
    }

    [Fact]
    public void EmailRendererEncodesTheTextAndDrawsTheButtonOnlyWithALink()
    {
        var creative = new MarketingCreative(Headline: "<script>alert(1)</script>", Preheader: "Anteprima", Body: "Riga uno\nRiga due\n\nSecondo",
            CallToAction: "Prenota", MediaUrls: [Photo1]);
        var html = MarketingEmailHtml.Render(creative, "Villa & Co", "https://api.example/visit");
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("Riga uno<br>Riga due", html);
        Assert.Contains("Villa &amp; Co", html);
        Assert.Contains($"src=\"{Photo1}\"", html);
        Assert.Contains("href=\"https://api.example/visit\"", html);
        Assert.Contains("Anteprima", html);
        Assert.DoesNotContain(">Prenota</a>", MarketingEmailHtml.Render(creative, "Villa", null));
    }

    [Fact]
    public void EmailSanitizerKeepsFormattingAndDropsScriptsHandlersSchemesAndForeignImages()
    {
        const string dirty = """
            <h2 onclick="x()">Ciao</h2><script>alert(1)</script><p style="color:red;position:fixed">Testo <a href="javascript:alert(1)">no</a>
            <a href="https://villa.example.org">sì</a></p><img src="https://tracker.example.com/p.gif"><img src="https://cdn.example.org/villa/1.jpg">
            <style>p{background:url(https://tracker.example.com)}</style><form><input name="pwd"></form>
            """;
        var clean = MarketingEmailHtml.Sanitize(dirty, url => url == Photo1);
        Assert.Contains("<h2>Ciao</h2>", clean);
        Assert.DoesNotContain("script", clean);
        Assert.DoesNotContain("onclick", clean);
        Assert.DoesNotContain("javascript:", clean);
        Assert.DoesNotContain("position", clean);
        Assert.DoesNotContain("tracker.example.com", clean);
        Assert.DoesNotContain("pwd", clean);
        Assert.Contains("style=\"color:", clean);
        Assert.Contains("href=\"https://villa.example.org\" target=\"_blank\"", clean);
        Assert.Contains(Photo1, clean);
    }

    [Fact]
    public async Task GenerationWithTheStudioWritesARichPostWithThePropertyPhotosAndAFirstVersion()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        AiRequest? sent = null;
        string? cacheKey = null;
        var ai = Ai(InstagramCopy, InstagramCopy);
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, key, _) => (sent, cacheKey) = (request, key))
            .ReturnsAsync(new AiGenerationResult(InstagramCopy, 1, 1, AiModelTier.Standard, false));
        var studio = Studio(seed.Db, ai.Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);

        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "instagram", "Vendemmia"), default);
        var firstKey = cacheKey;
        await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "instagram", "Vendemmia"), default);

        var creative = MarketingStudio.CreativeOf(asset);
        Assert.Equal("Ottobre tra le colline", creative.Headline);
        Assert.Equal(["Lucca", "toscanalife"], creative.Tags);
        Assert.Equal([Photo1, Photo2], creative.Media);
        Assert.Equal(MarketingChannelRules.Caption(creative), asset.Body);
        Assert.Equal(1, asset.Revision);
        Assert.Equal(MarketingStudio.RevisionSources.Generated, (await seed.Db.MarketingAssetRevisions.SingleAsync(r => r.AssetId == asset.Id)).Source);
        Assert.Contains(seed.Segment.Name, sent!.Prompt);
        Assert.True(sent.Temperature > 0.5);
        Assert.NotEqual(firstKey, cacheKey);
    }

    [Fact]
    public async Task ManualEditsAreCheckedVersionedAndRevokeTheApproval()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(InstagramCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "instagram", "Vendemmia"), default);
        asset.ApprovedAt = DateTime.UtcNow;
        await seed.Db.SaveChangesAsync();

        var edited = new MarketingCreative(Headline: "Nuovo titolo", Body: "Testo mio", Hashtags: ["Lucca"], MediaUrls: [Photo2]);
        await studio.UpdateContentAsync(scope, asset.Id, new ContentEdit("Titolo interno", edited, BaseRevision: 1), "host", default);
        Assert.Equal(2, asset.Revision);
        Assert.Null(asset.ApprovedAt);
        Assert.Equal("Nuovo titolo\n\nTesto mio\n\n#Lucca", asset.Body);

        var stale = await Assert.ThrowsAsync<DomainConflictException>(() =>
            studio.UpdateContentAsync(scope, asset.Id, new ContentEdit("Titolo", edited, BaseRevision: 1), "host", default));
        Assert.Equal("marketing_asset_changed", stale.Code);
        var foreign = await Assert.ThrowsAsync<DomainRuleException>(() => studio.UpdateContentAsync(scope, asset.Id,
            new ContentEdit("Titolo", edited with { MediaUrls = ["https://tracker.example.com/p.gif"] }), "host", default));
        Assert.Equal("marketing_media_invalid", foreign.Code);
        await Assert.ThrowsAsync<NotFoundException>(() =>
            studio.UpdateContentAsync(new HostScope(Guid.NewGuid()), asset.Id, new ContentEdit("Titolo", edited), "host", default));
    }

    [Fact]
    public async Task RefineRewritesWhatIsOnScreenAndRestoreBringsBackAVersion()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        const string refined = """
            {"subject":"Il tuo autunno a Lucca","headline":"Torna a casa","preheader":"Più breve","body":"Camino acceso.","callToAction":"Scopri le date",
             "html":"<p>Camino <strong>acceso</strong>.</p><img src=\"https://tracker.example.com/p.gif\"><script>x()</script>"}
            """;
        AiRequest? sent = null;
        var ai = Ai(EmailCopy, refined);
        var studio = Studio(seed.Db, ai.Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        ai.Invocations.Clear();
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult(refined, 1, 1, AiModelTier.Standard, false));

        var onScreen = MarketingStudio.CreativeOf(asset) with { Html = "<p>Il mio <em>testo</em></p>" };
        await studio.RefineAsync(scope, asset.Id, new RefineRequest("Più breve", Content: onScreen, BaseRevision: 1), "host", default);

        using (var prompt = JsonDocument.Parse(sent!.Prompt))
        {
            Assert.Equal("<p>Il mio <em>testo</em></p>", prompt.RootElement.GetProperty("current").GetProperty("html").GetString());
            Assert.Equal("Più breve", prompt.RootElement.GetProperty("instruction").GetString());
        }
        var creative = MarketingStudio.CreativeOf(asset);
        Assert.Equal("<p>Camino <strong>acceso</strong>.</p>", creative.Html);
        Assert.Equal([Photo1], creative.Media);
        Assert.Equal(2, asset.Revision);
        var revisions = await studio.RevisionsAsync(scope, asset.Id, default);
        Assert.Equal([2, 1], revisions.Select(r => r.Number));
        Assert.Equal("Più breve", revisions[0].Instruction);

        await studio.RestoreAsync(scope, asset.Id, 1, "host", default);
        Assert.Equal(3, asset.Revision);
        Assert.Null(MarketingStudio.CreativeOf(asset).Html);
        Assert.Equal("Torna a casa, in Toscana", MarketingStudio.CreativeOf(asset).Headline);
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => studio.RestoreAsync(scope, asset.Id, 9, "host", default));
        Assert.Equal("marketing_revision_not_found", missing.Code);
        var empty = await Assert.ThrowsAsync<DomainRuleException>(() => studio.RefineAsync(scope, asset.Id, new RefineRequest("  "), "host", default));
        Assert.Equal("marketing_instruction_invalid", empty.Code);
    }

    [Fact]
    public async Task EmailPreviewIsTheSentEmailAndStoresNothing()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);

        var saved = await studio.EmailPreviewAsync(scope, asset.Id, null, default);
        Assert.Equal("Il tuo autunno a Lucca", saved.Subject);
        Assert.Contains("Torna a casa, in Toscana", saved.Html);
        Assert.Contains($"/api/marketing/visit/{asset.Id:D}", saved.Html);
        Assert.Contains("utm_campaign", saved.Html);

        var draft = MarketingStudio.CreativeOf(asset) with { Html = "<h2>Bozza</h2><script>x()</script>" };
        var unsaved = await studio.EmailPreviewAsync(scope, asset.Id, new PreviewRequest("Altro oggetto", draft), default);
        Assert.Equal("Altro oggetto", unsaved.Subject);
        Assert.Contains("<h2>Bozza</h2>", unsaved.Html);
        Assert.DoesNotContain("<script>", unsaved.Html);
        Assert.Equal(1, (await seed.Db.MarketingAssets.AsNoTracking().SingleAsync(a => a.Id == asset.Id)).Revision);
    }

    [Fact]
    public async Task EmailPreview_ShowsTheSenderBlockAndTheSenderName_AsTheSendWill()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var org = await seed.Db.Orgs.SingleAsync(o => o.Id == seed.OrgId);
        org.DisplayName = "Villa Aurora";
        org.LegalName = "Aurora Ospitalità S.r.l.";
        await seed.Db.SaveChangesAsync();
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);

        var preview = await studio.EmailPreviewAsync(scope, asset.Id, null, default);

        Assert.Equal("Villa Aurora", preview.FromName);
        Assert.Contains("Comunicazione commerciale di Aurora Ospitalità S.r.l. (Villa Aurora)", preview.Html);
        Assert.Contains(">Annulla iscrizione</a>", preview.Html);
    }

    [Fact]
    public async Task Sender_SaysWhatTheFooterMisses_ForTheOrganizationOfTheScopeOnly()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var other = new OrgEntity
        {
            Name = "Altro",
            DisplayName = "Casa Sole",
            Slug = "altro-" + Guid.NewGuid().ToString("N")[..6],
            LegalName = "Altro S.r.l.",
            RegisteredOffice = "Via Verdi 2, 20100 Milano",
            ContactEmail = "titolare@altro-host.it",
        };
        seed.Db.Orgs.Add(other);
        await seed.Db.SaveChangesAsync();
        var studio = Studio(seed.Db, Ai().Object, FeatureFlags.MarketingContentStudio);

        var incomplete = await studio.SenderAsync(new HostScope(seed.OrgId), default);
        var complete = await studio.SenderAsync(new HostScope(other.Id), default);

        Assert.Equal(new MarketingSenderSummary("Host", "Host", false, false, false, null, false), incomplete);
        Assert.Equal(new MarketingSenderSummary("Casa Sole", "Altro S.r.l. (Casa Sole)", true, true, true, "titolare@altro-host.it", true), complete);
    }

    private static async Task<(MarketingAsset Asset, Campaign Campaign)> EmailWithCampaignAsync(Seed seed, MarketingStudio studio, CampaignStatus status)
    {
        var asset = await studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        var campaign = new Campaign { OrgId = seed.OrgId, SegmentId = seed.Segment.Id, PropertyId = seed.Property.Id, Subject = "s", Body = "b", Status = status };
        seed.Db.Campaigns.Add(campaign);
        asset.CampaignId = campaign.Id;
        await seed.Db.SaveChangesAsync();
        return (asset, campaign);
    }

    private static ApprovalQueueItem PendingItemOf(Seed seed, Campaign campaign) => new()
    {
        OrgId = seed.OrgId,
        ItemType = ApprovalItemTypes.Campaign,
        ItemId = campaign.Id,
        ContentText = ApprovalQueueRules.CampaignTextOf(campaign.Subject, campaign.Body),
        Status = ApprovalStatus.Pending,
        ExpiresAt = DateTime.UtcNow.AddDays(7),
        PropertyId = campaign.PropertyId,
    };

    [Theory]
    [InlineData(CampaignStatus.Sending)]
    [InlineData(CampaignStatus.Sent)]
    [InlineData(CampaignStatus.Failed)]
    public async Task UpdateContentAsync_CampaignThatStartedSending_SavesTheContentOnly(CampaignStatus status)
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, Mock.Of<IApprovalQueueService>(), FeatureFlags.MarketingContentStudio);
        var (asset, campaign) = await EmailWithCampaignAsync(seed, studio, status);

        await studio.UpdateContentAsync(new HostScope(seed.OrgId), asset.Id, new ContentEdit("Nuovo", MarketingStudio.CreativeOf(asset)), "host", default);

        Assert.Equal((2, "Nuovo"), (asset.Revision, asset.Subject));
        Assert.Equal((status, "s", "b"), (campaign.Status, campaign.Subject, campaign.Body));
    }

    [Fact]
    public async Task PendingCampaignWithoutAPendingItem_CannotChangeInTheStudio()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var approvals = new Mock<IApprovalQueueService>(MockBehavior.Strict);
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, approvals.Object, FeatureFlags.MarketingContentStudio);
        var (asset, campaign) = await EmailWithCampaignAsync(seed, studio, CampaignStatus.PendingApproval);
        var decided = PendingItemOf(seed, campaign);
        decided.Status = ApprovalStatus.Rejected;
        seed.Db.ApprovalQueueItems.Add(decided);
        await seed.Db.SaveChangesAsync();

        var refused = await Assert.ThrowsAsync<DomainConflictException>(() =>
            studio.UpdateContentAsync(new HostScope(seed.OrgId), asset.Id, new ContentEdit("Nuovo", MarketingStudio.CreativeOf(asset)), "host", default));
        Assert.Equal("marketing_campaign_in_approval", refused.Code);
        Assert.Equal(1, asset.Revision);
    }

    [Fact]
    public async Task PendingCampaignOfAnOrgWithoutCrmMarketing_CannotChangeInTheStudio()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var org = await seed.Db.Orgs.SingleAsync(o => o.Id == seed.OrgId);
        org.CommercialSignupJson = "{}";
        org.CommercialPaymentConfirmed = false;
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, new Mock<IApprovalQueueService>(MockBehavior.Strict).Object, FeatureFlags.MarketingContentStudio);
        var (asset, campaign) = await EmailWithCampaignAsync(seed, studio, CampaignStatus.PendingApproval);
        seed.Db.ApprovalQueueItems.Add(PendingItemOf(seed, campaign));
        await seed.Db.SaveChangesAsync();

        var refused = await Assert.ThrowsAsync<DomainConflictException>(() =>
            studio.UpdateContentAsync(new HostScope(seed.OrgId), asset.Id, new ContentEdit("Nuovo", MarketingStudio.CreativeOf(asset)), "host", default));
        Assert.Equal("marketing_campaign_in_approval", refused.Code);
    }

    [Fact]
    public async Task DraftOfAMissingForeignOrDismissedContent_IsNotFound()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(EmailCopy, EmailCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        var dismissed = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        dismissed.DismissedAt = DateTime.UtcNow;
        await seed.Db.SaveChangesAsync();

        foreach (var (caller, id) in new[] { (scope, Guid.NewGuid()), (new HostScope(Guid.NewGuid()), asset.Id), (scope, dismissed.Id) })
        {
            var missing = await Assert.ThrowsAsync<NotFoundException>(() => studio.DraftAsync(caller, id, null, default));
            Assert.Equal("marketing_asset_not_found", missing.Code);
        }
        Assert.Empty(seed.Db.Campaigns);
    }

    [Fact]
    public async Task ADraftFollowsALaterSaveOfChangedWords_AsANewVersion()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        var first = await studio.DraftAsync(scope, asset.Id, null, default, "host");
        Assert.Equal(1, asset.Revision);

        var again = await studio.DraftAsync(scope, asset.Id, new StudioEdit("Oggetto nuovo", "Testo riscritto"), default, "host");

        Assert.Equal(first, again);
        var campaign = await seed.Db.Campaigns.SingleAsync();
        Assert.Equal("Oggetto nuovo", campaign.Subject);
        Assert.Contains("Testo riscritto", campaign.Body);
        Assert.Equal(2, asset.Revision);
        var last = await seed.Db.MarketingAssetRevisions.OrderByDescending(r => r.Number).FirstAsync(r => r.AssetId == asset.Id);
        Assert.Equal((MarketingStudio.RevisionSources.Manual, "Oggetto nuovo", "host"), (last.Source, last.Subject, last.CreatedBy));

        var stale = await Assert.ThrowsAsync<DomainConflictException>(() => studio.UpdateContentAsync(scope, asset.Id,
            new ContentEdit("Altro", MarketingStudio.CreativeOf(asset), BaseRevision: 1), "host", default));
        Assert.Equal("marketing_asset_changed", stale.Code);
        var staleDraft = await Assert.ThrowsAsync<DomainConflictException>(() =>
            studio.DraftAsync(scope, asset.Id, new StudioEdit("Altro", "Altro testo", BaseRevision: 1), default, "host"));
        Assert.Equal("marketing_asset_changed", staleDraft.Code);
    }

    [Theory]
    [InlineData(CampaignStatus.PendingApproval, "marketing_campaign_in_approval")]
    [InlineData(CampaignStatus.Approved, "marketing_asset_locked")]
    public async Task ADraftThatLeftTheDraft_RefusesChangedWords_AndReturnsItsIdForTheSameOnes(CampaignStatus status, string code)
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        var id = await studio.DraftAsync(scope, asset.Id, null, default);
        var campaign = await seed.Db.Campaigns.SingleAsync();
        campaign.Status = status;
        await seed.Db.SaveChangesAsync();
        var body = campaign.Body;

        var refused = await Assert.ThrowsAsync<DomainConflictException>(() =>
            studio.DraftAsync(scope, asset.Id, new StudioEdit(asset.Subject, "Testo diverso"), default, "host"));

        Assert.Equal(code, refused.Code);
        Assert.Equal(body, campaign.Body);
        Assert.Equal(1, asset.Revision);
        Assert.Equal(id, await studio.DraftAsync(scope, asset.Id, new StudioEdit("  " + asset.Subject + " ", "\n" + asset.Body + "  "), default));
        Assert.Equal(id, await studio.DraftAsync(scope, asset.Id, null, default));
        Assert.Equal(id, await studio.DraftAsync(scope, asset.Id, new StudioEdit(null, null), default));
    }

    [Fact]
    public async Task ADraftWithoutTheStudioLayout_FollowsALaterEditAsParagraphsWithThePropertyLink()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai("""{"subject":"Autunno","body":"Primo testo","keywords":"","audience":"","budget":""}""").Object);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        Assert.Null(asset.ContentJson);
        await studio.DraftAsync(scope, asset.Id, null, default);

        await studio.DraftAsync(scope, asset.Id, new StudioEdit("Autunno", "Riga uno\nRiga due\n\nSecondo"), default);

        var campaign = await seed.Db.Campaigns.SingleAsync();
        Assert.StartsWith(MarketingEmailHtml.Paragraphs("Riga uno\nRiga due\n\nSecondo"), campaign.Body);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(campaign.Body, $"/api/marketing/visit/{asset.Id:D}"));
    }

    [Fact]
    public async Task ACampaignBodyTypedAsText_GetsTheSameParagraphsAndPropertyLinkAsAtTheCreation()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai().Object);
        var scope = new HostScope(seed.OrgId);
        var created = await studio.CreatePropertyDraftAsync(scope, seed.Property.Id, seed.Segment.Id, "Oggetto", MarketingEmailHtml.Paragraphs("Ciao <amici> & è\nfine"), false, default);
        var asset = await seed.Db.MarketingAssets.SingleAsync(a => a.CampaignId == created.Id);

        var body = await studio.CampaignBodyFromTextAsync(scope, created.Id, "Ciao <amici> & è\nfine", default);
        var orgWide = await studio.CampaignBodyFromTextAsync(scope, Guid.NewGuid(), "Testo", default);

        Assert.Equal(created.Body, body);
        Assert.Contains("Ciao &lt;amici&gt; &amp; &#232;<br>fine", body);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(body, $"/api/marketing/visit/{asset.Id:D}"));
        Assert.Equal(MarketingEmailHtml.Paragraphs("Testo"), orgWide);
    }

    [Fact]
    public async Task CampaignHtmlFromOutsideTheStudio_KeepsOnlyThePropertyPhotosAndSafeLinks()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai().Object);
        var scope = new HostScope(seed.OrgId);
        const string dirty = $"""<img src="https://tracker.example/p.gif"><img src="{Photo1}"><script>x()</script><p>Ciao <a href="http://x.example">no</a></p>""";

        var forProperty = await studio.SanitizeNewCampaignBodyAsync(scope, seed.Property.Id, dirty, default);
        var forOrg = await studio.SanitizeNewCampaignBodyAsync(scope, null, dirty, default);

        Assert.Contains(Photo1, forProperty);
        Assert.DoesNotContain("tracker.example", forProperty);
        Assert.DoesNotContain("script", forProperty);
        Assert.DoesNotContain("http://x.example", forProperty);
        Assert.Contains("<p>Ciao", forProperty);
        Assert.DoesNotContain("<img", forOrg);
        Assert.Contains("<p>Ciao", forOrg);
    }

    [Fact]
    public async Task ADraftCampaignFollowsTheEditedEmail()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        var campaignId = await studio.DraftAsync(scope, asset.Id, null, default);
        var campaign = await seed.Db.Campaigns.SingleAsync(c => c.Id == campaignId);
        Assert.Contains("Torna a casa, in Toscana", campaign.Body);

        await studio.UpdateContentAsync(scope, asset.Id,
            new ContentEdit("Oggetto nuovo", MarketingStudio.CreativeOf(asset) with { Headline = "Titolo cambiato" }), "host", default);
        Assert.Equal("Oggetto nuovo", campaign.Subject);
        Assert.Contains("Titolo cambiato", campaign.Body);
    }

    [Theory]
    [InlineData("  Ciao!\n\nAbbiamo acceso il camino.\n", true)]
    [InlineData("Ciao! Testo riscritto a mano.", false)]
    public async Task ADraftKeepsTheVisualLayoutUnlessTheWordsChanged(string sentBody, bool keepsLayout)
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Ai(EmailCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Autunno"), default);
        await studio.UpdateContentAsync(scope, asset.Id,
            new ContentEdit(asset.Subject, MarketingStudio.CreativeOf(asset) with { Html = "<p><strong>Layout</strong> visivo</p>" }), "host", default);

        var campaignId = await studio.DraftAsync(scope, asset.Id, new StudioEdit(asset.Subject, sentBody), default);

        var campaign = await seed.Db.Campaigns.SingleAsync(c => c.Id == campaignId);
        Assert.Equal(keepsLayout, campaign.Body.Contains("<strong>Layout</strong>", StringComparison.Ordinal));
        Assert.Equal(keepsLayout, MarketingStudio.CreativeOf(asset).Html is not null);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.SerializationFailure, null, true)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, null, true)]
    [InlineData(PostgresErrorCodes.UniqueViolation, "IX_MarketingAssetRevisions_AssetId_Number", true)]
    [InlineData(PostgresErrorCodes.UniqueViolation, "IX_Campaigns_Something", false)]
    [InlineData(PostgresErrorCodes.UniqueViolation, null, false)]
    [InlineData(PostgresErrorCodes.StringDataRightTruncation, "IX_MarketingAssetRevisions_AssetId_Number", false)]
    public void DraftSave_ADatabaseError_IsAConcurrentEditOnlyForASerializationFailureADeadlockOrTheSameRevisionNumber(
        string sqlState, string? constraint, bool conflict)
    {
        var postgres = new PostgresException("the database refused it", "ERROR", "ERROR", sqlState, constraintName: constraint);
        var wrapped = new DbUpdateException("save failed", postgres);
        var nested = new InvalidOperationException("commit failed", postgres);
        var method = typeof(MarketingStudio).GetMethod("IsWriteConflict", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(conflict, (bool)method.Invoke(null, [postgres])!);
        Assert.Equal(conflict, (bool)method.Invoke(null, [wrapped])!);
        Assert.Equal(conflict, (bool)method.Invoke(null, [nested])!);
    }

    [Fact]
    public void DraftSave_ASaveErrorWithoutADatabaseConflict_IsNotAConcurrentEdit()
    {
        var method = typeof(MarketingStudio).GetMethod("IsWriteConflict", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.False((bool)method.Invoke(null, [new DbUpdateException("value too long")])!);
    }
}
