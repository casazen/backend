using System.Text.Json;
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
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingBrandSubjectTests
{
    internal const string PublicSite = "https://public.example.test";
    internal const string Hero = "https://cdn.example.org/brand/cover.jpg";
    internal const string SeaPhoto = "https://cdn.example.org/mare/1.jpg";
    internal const string PromoImage = "https://storage.example.test/orgs/x/marketing/media/promo-1.jpg";
    internal const string HomeNote = "Terrazza panoramica sul lago";

    internal const string InstagramCopy = """
        {"subject":"Festa del borgo","headline":"Sabato si balla in piazza","body":"Musica e mercato nel borgo.","callToAction":"Scrivici",
         "hashtags":["borgo"],"keywords":"","audience":"","budget":""}
        """;

    internal const string EmailCopy = """
        {"subject":"La festa del borgo","headline":"Ci vediamo in piazza","preheader":"Musica e mercato sabato sera","body":"Ciao!\n\nSabato si fa festa.",
         "callToAction":"","hashtags":"","keywords":"","audience":"","budget":""}
        """;

    internal static MarketingStudio Studio(AppDbContext db, IAiProvider ai, params string[] flags)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:ApiBaseUrl"] = "https://api.example" }).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(db, Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        var sites = new PublicOrgSiteUrls(new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = PublicSite })),
            Options.Create(new PublicHostOptions()), Mock.Of<IEntitlementService>());
        return new MarketingStudio(db, ai, Mock.Of<IWebSearchClient>(), sites, new MarketingAiQuota(db, config, TimeProvider.System), config,
            campaigns, TimeProvider.System, null!, new MarketingContentStudioTests.Flags(flags));
    }

    internal static Mock<IAiProvider> RecordingAi(List<AiRequest> sent, params string[] answers)
    {
        var queue = new Queue<string>(answers);
        var ai = new Mock<IAiProvider>();
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent.Add(request))
            .ReturnsAsync(() => new AiGenerationResult(queue.Dequeue(), 1, 1, AiModelTier.Standard, false));
        return ai;
    }

    // A second home with its photo and a host's note on the first: none of them may reach a content of no home.
    private static async Task<MarketingContentStudioTests.Seed> SeedAsync()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var org = await seed.Db.Orgs.SingleAsync(o => o.Id == seed.OrgId);
        org.DisplayName = "Borgo Antico";
        org.Tagline = "Ospitalità nel borgo";
        org.HeroImageUrl = Hero;
        seed.Db.Add(new Property { OrgId = seed.OrgId, OwnerId = "socio", Name = "Casa del Mare", City = "Viareggio", Country = "IT", PhotoUrls = [SeaPhoto] });
        var settings = await seed.Db.MarketingStudioSettings.SingleAsync(s => s.OrgId == seed.OrgId);
        settings.PropertyNotesJson = JsonSerializer.Serialize(new Dictionary<Guid, string> { [seed.Property.Id] = HomeNote });
        seed.Db.Add(new MarketingMediaItem
        {
            OrgId = seed.OrgId,
            Kind = MarketingMediaKinds.Promo,
            Url = PromoImage,
            StorageKey = "orgs/x/marketing/media/promo-1.jpg",
            ContentType = "image/jpeg",
            Width = 1080,
            Height = 1350,
            CreatedAt = DateTime.UtcNow,
        });
        await seed.Db.SaveChangesAsync();
        return seed;
    }

    private static StudioBrief Brief(MarketingContentStudioTests.Seed seed, string channel = "instagram", Guid? propertyId = null,
        string? kind = MarketingSubjectKinds.Brand) =>
        new(propertyId, seed.Segment.Id, channel, "Festa del borgo sabato in piazza", SubjectKind: kind);

    [Fact]
    public async Task Generate_ForNoHome_SpeaksOfTheBrandWithoutAnyPhotoOrFactOfTheHomes_AndLinksTheSite()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var sent = new List<AiRequest>();
        var studio = Studio(seed.Db, RecordingAi(sent, InstagramCopy).Object, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);

        var asset = await studio.GenerateAsync(new HostScope(seed.OrgId), Brief(seed), default);

        Assert.Null(asset.PropertyId);
        Assert.Equal(MarketingSubjectKinds.Brand, asset.SubjectKind);
        Assert.Equal([Hero], MarketingStudio.CreativeOf(asset).Media);
        Assert.False(asset.ExternalDestination);
        Assert.StartsWith(PublicSite, asset.Destination);
        var request = Assert.Single(sent);
        using var prompt = JsonDocument.Parse(request.Prompt);
        var brand = prompt.RootElement.GetProperty("brand");
        Assert.Equal("Borgo Antico", brand.GetProperty("name").GetString());
        Assert.Equal("Ospitalità nel borgo", brand.GetProperty("tagline").GetString());
        Assert.False(prompt.RootElement.TryGetProperty("portfolio", out var portfolio), portfolio.ToString());
        Assert.False(prompt.RootElement.TryGetProperty("propertyNotes", out var notes), notes.ToString());
        foreach (var fact in new[] { "Villa Aurora", "Casa del Mare", "Viareggio", "Lucca", HomeNote })
            Assert.DoesNotContain(fact, request.Prompt);
        Assert.Contains("never describe or promote a specific home", request.SystemPrompt);
        Assert.Contains("(photo or carousel of the event or the brand)", request.SystemPrompt);
        Assert.DoesNotContain("portfolio.places", request.SystemPrompt);
    }

    [Fact]
    public async Task Generate_ForNoHomeWithTheFlagOff_IsRefusedAsAMissingHome()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => studio.GenerateAsync(new HostScope(seed.OrgId), Brief(seed), default));

        Assert.Equal("property_not_found", refused.Code);
    }

    [Fact]
    public async Task Generate_ForNoHomeByAHostOfOwnHomesOnly_IsForbidden()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);

        var refused = await Assert.ThrowsAsync<DomainForbiddenException>(() =>
            studio.GenerateAsync(new HostScope(seed.OrgId, OwnerId: "host"), Brief(seed), default));

        Assert.Equal(MarketingScope.OrgWideOnly, refused.Code);
    }

    [Fact]
    public async Task Generate_ForNoHomeNamingAHome_OrForAnUnknownSubject_IsRefused()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);
        var scope = new HostScope(seed.OrgId);

        var withHome = await Assert.ThrowsAsync<DomainRuleException>(() => studio.GenerateAsync(scope, Brief(seed, propertyId: seed.Property.Id), default));
        var unknown = await Assert.ThrowsAsync<DomainRuleException>(() => studio.GenerateAsync(scope, Brief(seed, kind: "event"), default));

        Assert.Equal(MarketingSubjectKinds.InvalidCode, withHome.Code);
        Assert.Equal(MarketingSubjectKinds.InvalidCode, unknown.Code);
    }

    [Fact]
    public async Task Media_ForNoHome_IsOnlyTheOrgCover()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);

        var media = await studio.MediaAsync(new HostScope(seed.OrgId), null, default, MarketingSubjectKinds.Brand);

        Assert.Equal([Hero], media);
    }

    [Fact]
    public async Task UpdateContent_OfANoHomeContent_TakesTheLibraryImagesButNeverAPhotoOfAHome()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, MarketingContentStudioTests.Ai(InstagramCopy).Object,
            FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes, FeatureFlags.MarketingMediaLibrary);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, Brief(seed), default);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => studio.UpdateContentAsync(scope, asset.Id,
            new ContentEdit("Festa", new MarketingCreative(Body: "Festa", MediaUrls: [SeaPhoto])), "host", default));
        await studio.UpdateContentAsync(scope, asset.Id, new ContentEdit("Festa", new MarketingCreative(Body: "Festa", MediaUrls: [PromoImage, Hero])), "host", default);

        Assert.Equal("marketing_media_invalid", refused.Code);
        Assert.Equal([PromoImage, Hero], MarketingStudio.CreativeOf(asset).Media);
    }

    [Fact]
    public async Task Refine_OfANoHomeContent_KeepsSpeakingOfTheBrand()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var sent = new List<AiRequest>();
        var studio = Studio(seed.Db, RecordingAi(sent, InstagramCopy, InstagramCopy).Object, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, Brief(seed), default);

        await studio.RefineAsync(scope, asset.Id, new RefineRequest("Più breve"), "host", default);

        Assert.Equal(2, sent.Count);
        Assert.Contains("\"brand\"", sent[1].Prompt);
        Assert.DoesNotContain("Casa del Mare", sent[1].Prompt);
        Assert.DoesNotContain(HomeNote, sent[1].Prompt);
        Assert.Contains("never describe or promote a specific home", sent[1].SystemPrompt);
    }

    [Fact]
    public async Task CreateStudioDraft_ForNoHome_IsACampaignOfTheOrgWithTheSiteLinkAndTheSubjectKept()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingCampaignViewer, FeatureFlags.MarketingAllHomes);

        var campaign = await studio.CreateStudioDraftAsync(new HostScope(seed.OrgId), null, seed.Segment.Id, "Festa del borgo", "Sabato si fa festa.", null,
            false, "host", default, MarketingSubjectKinds.Brand);

        var asset = await seed.Db.MarketingAssets.SingleAsync(a => a.CampaignId == campaign.Id);
        Assert.Null(campaign.PropertyId);
        Assert.Equal(MarketingSubjectKinds.Brand, asset.SubjectKind);
        Assert.StartsWith(PublicSite, asset.Destination);
        Assert.Contains("Visita il nostro sito", campaign.Body);
        Assert.DoesNotContain("Scopri le nostre case", campaign.Body);

        var copy = await studio.DuplicateCampaignAsync(new HostScope(seed.OrgId), campaign, "host", default);
        Assert.Equal(MarketingSubjectKinds.Brand, (await seed.Db.MarketingAssets.SingleAsync(a => a.CampaignId == copy)).SubjectKind);
    }

    [Fact]
    public async Task ApplyTemplate_ForNoHome_NamesTheBrandAndStoresTheSubject()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Mock.Of<IAiProvider>(),
            FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingEmailTemplates, FeatureFlags.MarketingAllHomes);

        var applied = await studio.ApplyTemplateAsync(new HostScope(seed.OrgId), new TemplateApply("autumn", "it", null, seed.Segment.Id,
            SubjectKind: MarketingSubjectKinds.Brand), "host", default);

        var asset = await seed.Db.MarketingAssets.SingleAsync(a => a.Id == applied.AssetId);
        var creative = MarketingStudio.CreativeOf(asset);
        Assert.Equal(MarketingSubjectKinds.Brand, asset.SubjectKind);
        Assert.Null(asset.PropertyId);
        Assert.DoesNotContain(SeaPhoto, creative.Media);
        Assert.DoesNotContain("Villa Aurora", asset.Subject + creative.Body + creative.Headline);
        Assert.DoesNotContain("Casa del Mare", asset.Subject + creative.Body + creative.Headline);
    }

    [Fact]
    public async Task SanitizeCampaignBody_ForNoHome_KeepsTheOrgImagesAndDropsThePhotosOfTheHomes()
    {
        var seed = await SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed.Db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);
        var html = $"<p>Festa</p><img src=\"{Hero}\"><img src=\"{SeaPhoto}\">";

        var clean = await studio.SanitizeNewCampaignBodyAsync(new HostScope(seed.OrgId), null, html, default, MarketingSubjectKinds.Brand);

        Assert.Contains(Hero, clean);
        Assert.DoesNotContain(SeaPhoto, clean);
    }
}
