using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Marketing;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingAllHomesTests
{
    private const string PublicSite = "https://public.example.test";
    private const string SeaPhoto = "https://cdn.example.org/mare/1.jpg";
    private const string PlacePhoto = "https://storage.example.test/orgs/x/marketing/media/place-1.jpg";

    private const string InstagramCopy = """
        {"subject":"Le nostre case","headline":"Tra colline e mare","body":"Scegli la tua casa per l'autunno.","callToAction":"Scopri le case",
         "hashtags":["Toscana"],"keywords":"","audience":"","budget":""}
        """;

    private static MarketingStudio Studio(MarketingContentStudioTests.Seed seed, IAiProvider ai, params string[] flags)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:ApiBaseUrl"] = "https://api.example" }).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(seed.Db, Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        var sites = new PublicOrgSiteUrls(new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = PublicSite })),
            Options.Create(new PublicHostOptions()), Mock.Of<IEntitlementService>());
        return new MarketingStudio(seed.Db, ai, Mock.Of<IWebSearchClient>(), sites, new MarketingAiQuota(seed.Db, config, TimeProvider.System), config,
            campaigns, TimeProvider.System, null!, new MarketingContentStudioTests.Flags(flags));
    }

    private static async Task<Property> SecondHomeAsync(MarketingContentStudioTests.Seed seed)
    {
        var home = new Property
        {
            OrgId = seed.OrgId,
            OwnerId = "socio",
            Name = "Casa del Mare",
            City = "Viareggio",
            Country = "IT",
            PhotoUrls = [SeaPhoto],
            CreatedAt = DateTime.UtcNow.AddMinutes(5),
        };
        seed.Db.Add(home);
        await seed.Db.SaveChangesAsync();
        return home;
    }

    private static async Task<MarketingMediaItem> PlaceItemAsync(MarketingContentStudioTests.Seed seed)
    {
        var item = new MarketingMediaItem
        {
            OrgId = seed.OrgId,
            Kind = MarketingMediaKinds.Place,
            Url = PlacePhoto,
            StorageKey = "orgs/x/marketing/media/place-1.jpg",
            ContentType = "image/jpeg",
            Width = 1600,
            Height = 1066,
            Credit = "Mario Rossi / Wikimedia Commons",
            License = "CC BY-SA 4.0",
            SourceUrl = "https://commons.wikimedia.org/wiki/File:Lucca.jpg",
            CreatedAt = DateTime.UtcNow,
        };
        seed.Db.Add(item);
        await seed.Db.SaveChangesAsync();
        return item;
    }

    [Fact]
    public async Task Generate_ForAllHomes_WritesAboutThePortfolioWithThePhotosOfEveryHomeAndLinksTheLanding()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        await SecondHomeAsync(seed);
        AiRequest? sent = null;
        var ai = new Mock<IAiProvider>();
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult(InstagramCopy, 1, 1, AiModelTier.Standard, false));
        var studio = Studio(seed, ai.Object, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);

        var asset = await studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(null, seed.Segment.Id, "instagram", "Autunno"), default);

        var creative = MarketingStudio.CreativeOf(asset);
        Assert.Null(asset.PropertyId);
        Assert.Contains("https://cdn.example.org/villa/1.jpg", creative.Media);
        Assert.Contains(SeaPhoto, creative.Media);
        Assert.Equal(SeaPhoto, creative.Media[1]);
        Assert.False(asset.ExternalDestination);
        Assert.StartsWith(PublicSite, asset.Destination);
        Assert.Contains("\"portfolio\"", sent!.Prompt);
        Assert.Contains("Casa del Mare", sent.Prompt);
        Assert.Contains("Viareggio", sent.Prompt);
        Assert.DoesNotContain("\"propertyNotes\"", sent.Prompt);
    }

    [Fact]
    public async Task Generate_ForAllHomesWithTheFlagOff_IsRefusedAsAMissingHome()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(null, seed.Segment.Id, "instagram", "Autunno"), default));

        Assert.Equal("property_not_found", refused.Code);
    }

    [Fact]
    public async Task Generate_ForAllHomesByAHostOfOwnHomesOnly_IsForbidden()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);

        var refused = await Assert.ThrowsAsync<DomainForbiddenException>(() =>
            studio.GenerateAsync(new HostScope(seed.OrgId, OwnerId: "host"), new StudioBrief(null, seed.Segment.Id, "instagram", "Autunno"), default));

        Assert.Equal(MarketingScope.OrgWideOnly, refused.Code);
    }

    [Fact]
    public async Task Media_ForAllHomes_ListsThePhotosOfEveryHomeOneHomeAtATime()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        await SecondHomeAsync(seed);
        var studio = Studio(seed, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);

        var media = await studio.MediaAsync(new HostScope(seed.OrgId), null, default);

        Assert.Equal(["https://cdn.example.org/villa/1.jpg", SeaPhoto, "https://cdn.example.org/villa/2.jpg"], media);
    }

    [Fact]
    public async Task UpdateContent_WithAPhotoOfTheLibrary_IsAcceptedAndCreditsItInTheCaption()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        await PlaceItemAsync(seed);
        var studio = Studio(seed, MarketingContentStudioTests.Ai(InstagramCopy).Object,
            FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingMediaLibrary);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "instagram", "Autunno"), default);

        var forged = new MarketingCreative(Body: "Lucca in autunno", MediaUrls: [PlacePhoto], Credits: ["inventato"]);
        await studio.UpdateContentAsync(scope, asset.Id, new ContentEdit("Lucca", forged), "host", default);

        var saved = MarketingStudio.CreativeOf(asset);
        var credit = MarketingMediaLibrary.CreditLine("Mario Rossi / Wikimedia Commons", "CC BY-SA 4.0");
        Assert.Equal([credit], saved.CreditLines);
        Assert.EndsWith(credit, asset.Body);
        Assert.DoesNotContain("inventato", asset.Body);
    }

    [Fact]
    public async Task UpdateContent_WithAPhotoOfTheLibraryWhileTheLibraryIsOff_IsRefused()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        await PlaceItemAsync(seed);
        var studio = Studio(seed, MarketingContentStudioTests.Ai(InstagramCopy).Object, FeatureFlags.MarketingContentStudio);
        var scope = new HostScope(seed.OrgId);
        var asset = await studio.GenerateAsync(scope, new StudioBrief(seed.Property.Id, seed.Segment.Id, "instagram", "Autunno"), default);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => studio.UpdateContentAsync(scope, asset.Id,
            new ContentEdit("Lucca", new MarketingCreative(Body: "Lucca", MediaUrls: [PlacePhoto])), "host", default));

        Assert.Equal("marketing_media_invalid", refused.Code);
    }

    [Fact]
    public void EmailRenderer_PrintsTheCreditsOfTheImagesEncoded()
    {
        var creative = new MarketingCreative(Body: "Testo", MediaUrls: [PlacePhoto], Credits: ["📷 Anna <Bianchi> · CC BY 4.0"]);

        var html = MarketingEmailHtml.Render(creative, "Villa", null);

        Assert.Contains("Anna &lt;Bianchi&gt;", html);
        Assert.DoesNotContain("<Bianchi>", html);
        Assert.Equal("Testo\n\n📷 Anna <Bianchi> · CC BY 4.0", MarketingChannelRules.Caption(creative));
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("999999")]
    public async Task Events_ForAComuneOutsideTheOfficialList_AreRefused(string code)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);
        var from = new DateOnly(2027, 5, 1);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            studio.EventsAsync(new HostScope(seed.OrgId), new EventRequest(null, from, from.AddDays(30), code), default));

        Assert.Equal("marketing_place_invalid", refused.Code);
    }

    [Fact]
    public async Task Events_ByComuneWithTheFlagOff_AreRefused()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        seed.Db.Add(new Comune { IstatCode = "046017", Name = "Lucca", DisplayName = "Lucca (LU)", NormalizedName = "lucca", IsActive = true });
        await seed.Db.SaveChangesAsync();
        var studio = Studio(seed, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio);
        var from = new DateOnly(2027, 5, 1);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            studio.EventsAsync(new HostScope(seed.OrgId), new EventRequest(null, from, from.AddDays(30), "046017"), default));

        Assert.Equal("marketing_place_invalid", refused.Code);
    }

    [Fact]
    public async Task Settings_ANewsletterForAllHomes_IsSavedOnlyWithTheFlag()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var scope = new HostScope(seed.OrgId);
        var off = Studio(seed, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio);
        var on = Studio(seed, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);
        var settings = await on.SettingsAsync(scope, default);
        var allHomes = settings with { Newsletter = settings.Newsletter with { Enabled = true, PropertyId = null, SegmentId = seed.Segment.Id } };

        await Assert.ThrowsAsync<DomainRuleException>(() => off.SaveSettingsAsync(scope, allHomes, default));
        await on.SaveSettingsAsync(scope, allHomes, default);

        var saved = await on.SettingsAsync(scope, default);
        Assert.True(saved.Newsletter.Enabled);
        Assert.Null(saved.Newsletter.PropertyId);
    }
}
