using System.Text.Json;
using System.Xml.Linq;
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

public class MarketingTemplatesTests
{
    private const string Cover = "https://cdn.example.org/villa/1.jpg";
    private const string PublicSite = "https://public.example.test";

    private static readonly string[] AllFlags =
        [FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingEmailTemplates, FeatureFlags.MarketingAllHomes];

    private static MarketingStudio Studio(MarketingContentStudioTests.Seed seed, IAiProvider ai, TimeProvider? clock = null, string[]? flags = null)
    {
        var config = new ConfigurationBuilder().AddConfiguration(CommercialTestWorkspace.Configuration).AddInMemoryCollection(new Dictionary<string, string?> { ["App:ApiBaseUrl"] = "https://api.example" }).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(seed.Db, Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        var sites = new PublicOrgSiteUrls(new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = PublicSite })),
            Options.Create(new PublicHostOptions()), Mock.Of<IEntitlementService>());
        return new MarketingStudio(seed.Db, ai, Mock.Of<IWebSearchClient>(), sites, new MarketingAiQuota(seed.Db, config, TimeProvider.System), config,
            campaigns, clock ?? TimeProvider.System, null!, new MarketingContentStudioTests.Flags(flags ?? AllFlags));
    }

    private static string TemplateJson(string subject, string body) => JsonSerializer.Serialize(new
    {
        name = "Weekend benessere",
        subject,
        preheader = "Due giorni per te",
        headline = "Il tuo weekend di pace",
        body,
        callToAction = "Prenota ora",
    });

    private const string ItalianBody = "Ti aspettiamo a {{property_name}} per un weekend di calma: il tempo per te, le passeggiate e la cena con calma.\n\nCon {{discount}} di sconto è il momento giusto per tornare nella nostra casa.";
    private const string EnglishBody = "We are waiting for you at {{property_name}} for a quiet weekend: time for you and your walks.\n\nWith {{discount}} off this is the right time to come back to our home.";

    private static List<string> ResxKeys(string fileName)
    {
        var dir = System.AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "Casazen.sln")) && !File.Exists(Path.Combine(dir, "Casazen.slnx"))) dir = Path.GetDirectoryName(dir)!;
        var path = Path.Combine(dir, "Casazen.Infrastructure", "Marketing", fileName);
        return XDocument.Load(path).Root!.Elements("data").Select(e => (string)e.Attribute("name")!).ToList();
    }

    [Fact]
    public void Texts_ItalianAndEnglish_HaveTheSameKeysOnce()
    {
        var italian = ResxKeys("MarketingTemplateTexts.resx");
        var english = ResxKeys("MarketingTemplateTexts.en.resx");

        Assert.Equal(italian.Order(StringComparer.Ordinal), english.Order(StringComparer.Ordinal));
        Assert.Equal(italian.Count, italian.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Catalog_EveryTemplateHasBothLanguagesWithTheSameKnownVariablesAndRealAudiences()
    {
        foreach (var template in MarketingTemplateCatalog.All)
        {
            var italian = MarketingTemplateTexts.Content(template.Key, "it");
            var english = MarketingTemplateTexts.Content(template.Key, "en");
            Assert.False(MarketingTemplateVariables.HasUnknown(italian), template.Key);
            Assert.Equal(MarketingTemplateVariables.Used(italian.Texts), MarketingTemplateVariables.Used(english.Texts));
            Assert.NotEqual(italian.Body, english.Body);
            Assert.True(MarketingTemplateThemes.IsValid(template.Theme), template.Key);
            Assert.All(template.Audiences, key => Assert.NotNull(MarketingSystemSegments.Find(key)));
            Assert.All(template.Months, month => Assert.InRange(month, 1, 12));
            Assert.NotEmpty(MarketingTemplateTexts.Name(template.Key, "en"));
        }
        Assert.Contains(MarketingTemplateCatalog.All, t => t.Key == MarketingTemplateCatalog.Blank && !t.Listed);
    }

    [Fact]
    public void Variables_RenderInOnePassAndRefuseUnknownOrMissingNames()
    {
        var values = new Dictionary<string, string> { ["discount"] = "{{city}}", ["city"] = "Lucca" };

        Assert.Equal("Sconto {{city}} a Lucca", MarketingTemplateVariables.Render("Sconto {{ discount }} a {{city}}", values));
        Assert.Equal(MarketingTemplateVariables.UnknownCode,
            Assert.Throws<DomainRuleException>(() => MarketingTemplateVariables.Render("Ciao {{first_name}}", values)).Code);
        Assert.Equal(MarketingTemplateVariables.MissingCode,
            Assert.Throws<DomainRuleException>(() => MarketingTemplateVariables.Render("{{offer_period}}", values)).Code);
        Assert.Equal("[periodo]", MarketingTemplateVariables.Render("{{offer_period}}", values, _ => "[periodo]"));
        Assert.Equal(["discount", "offer_period", "min_nights"],
            MarketingTemplateVariables.InputsOf(MarketingTemplateTexts.Content("last-minute", "it")));
    }

    [Theory]
    [InlineData("min_nights", "3", null)]
    [InlineData("min_nights", "0", MarketingTemplateVariables.InvalidCode)]
    [InlineData("min_nights", "tre", MarketingTemplateVariables.InvalidCode)]
    [InlineData("discount", "  ", MarketingTemplateVariables.MissingCode)]
    [InlineData("discount", "10%\naltro", MarketingTemplateVariables.InvalidCode)]
    [InlineData("discount", "{{city}}", MarketingTemplateVariables.InvalidCode)]
    [InlineData("discount", "10%", null)]
    public void Variables_CheckTheHostValues(string name, string value, string? expected) =>
        Assert.Equal(expected, MarketingTemplateVariables.CheckValue(name, value));

    [Fact]
    public async Task Templates_ListThePresetsInTheLanguageWithTheSeasonFirstAndTheOrgOnes()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        seed.Db.MarketingTemplates.Add(new MarketingTemplate
        {
            OrgId = seed.OrgId,
            Language = "en",
            Name = "Wellness",
            Theme = MarketingTemplateThemes.Offer,
            Source = MarketingTemplateSources.Ai,
            ContentJson = JsonSerializer.Serialize(new MarketingTemplateContent("Hi", "", "", "Body {{discount}}", "Book")),
            Revision = 1,
        });
        seed.Db.MarketingTemplates.Add(new MarketingTemplate { OrgId = Guid.NewGuid(), Language = "en", Name = "Other org", Theme = "offer", ContentJson = "{}" });
        await seed.Db.SaveChangesAsync();
        var october = new FakeTimeProvider(new DateTimeOffset(2026, 10, 5, 10, 0, 0, TimeSpan.Zero));

        var list = await Studio(seed, Mock.Of<IAiProvider>(), october).TemplatesAsync(new HostScope(seed.OrgId), "en", default);

        Assert.Equal("en", list.Language);
        Assert.Equal("autumn", list.Templates[0].Key);
        Assert.Equal("Autumn", list.Templates[0].Name);
        Assert.DoesNotContain(list.Templates, t => t.Key == MarketingTemplateCatalog.Blank);
        var mine = Assert.Single(list.Templates, t => t.Kind == "org");
        Assert.Equal("Wellness", mine.Name);
        Assert.Equal(["discount"], mine.Inputs);
        Assert.True(list.CanEdit);
        await Assert.ThrowsAsync<DomainRuleException>(() => Studio(seed, Mock.Of<IAiProvider>()).TemplatesAsync(new HostScope(seed.OrgId), "xx", default));
    }

    [Fact]
    public async Task Apply_NewContent_FillsTheHomeAndTheOfferWithTheCoverAndATemplateVersion()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>());

        var applied = await studio.ApplyTemplateAsync(new HostScope(seed.OrgId), new TemplateApply("comeback-discount", "it", seed.Property.Id, seed.Segment.Id,
            new Dictionary<string, string> { ["discount"] = "15%", ["offer_period"] = "entro il 30 novembre" }), "host", default);

        var asset = await seed.Db.MarketingAssets.SingleAsync(a => a.Id == applied.AssetId);
        var creative = MarketingStudio.CreativeOf(asset);
        Assert.Equal("15% di sconto per tornare a Villa Aurora", asset.Subject);
        Assert.Contains("entro il 30 novembre", creative.Body);
        Assert.Contains("Lucca", creative.Body);
        Assert.DoesNotContain("{{", creative.Body);
        Assert.Equal([Cover], creative.Media);
        Assert.Equal("comeback-discount", asset.TemplateKey);
        Assert.Equal(seed.Segment.Id, asset.SegmentId);
        Assert.Equal("https://villa.example.org", asset.Destination);
        var revision = await seed.Db.MarketingAssetRevisions.SingleAsync(r => r.AssetId == asset.Id);
        Assert.Equal(MarketingStudio.RevisionSources.Template, revision.Source);
        Assert.Equal("Sconto per tornare", revision.Instruction);
        Assert.Equal("host", revision.CreatedBy);
    }

    [Fact]
    public async Task Apply_WithoutTheOfferOrTheGroup_IsRefusedAndStoresNothing()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>());
        var scope = new HostScope(seed.OrgId);

        var missing = await Assert.ThrowsAsync<DomainRuleException>(() => studio.ApplyTemplateAsync(scope,
            new TemplateApply("comeback-discount", "it", seed.Property.Id, seed.Segment.Id, new() { ["discount"] = "15%" }), "host", default));
        var noGroup = await Assert.ThrowsAsync<DomainRuleException>(() => studio.ApplyTemplateAsync(scope,
            new TemplateApply("autumn", "it", seed.Property.Id), "host", default));
        var unknown = await Assert.ThrowsAsync<DomainRuleException>(() => studio.ApplyTemplateAsync(scope,
            new TemplateApply("autumn", "it", seed.Property.Id, seed.Segment.Id, new() { ["first_name"] = "Anna" }), "host", default));
        await Assert.ThrowsAsync<NotFoundException>(() => studio.ApplyTemplateAsync(scope,
            new TemplateApply("birthday", "it", seed.Property.Id, seed.Segment.Id), "host", default));

        Assert.Equal(MarketingTemplateVariables.MissingCode, missing.Code);
        Assert.Equal("marketing_segment_required", noGroup.Code);
        Assert.Equal(MarketingTemplateVariables.UnknownCode, unknown.Code);
        Assert.Empty(seed.Db.MarketingAssets);
    }

    [Fact]
    public async Task Apply_ForAllHomes_SpeaksForTheBrandAndItsPlacesAndLinksTheSite()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var org = await seed.Db.Orgs.SingleAsync(o => o.Id == seed.OrgId);
        org.DisplayName = "Case Toscane";
        seed.Property.IsActive = true;
        seed.Property.RentalMode = RentalMode.Short;
        seed.Db.Add(new Property { OrgId = seed.OrgId, OwnerId = "socio", Name = "Casa del Mare", City = "Viareggio", Country = "IT", IsActive = true, RentalMode = RentalMode.Short });
        await seed.Db.SaveChangesAsync();

        var applied = await Studio(seed, Mock.Of<IAiProvider>()).ApplyTemplateAsync(new HostScope(seed.OrgId),
            new TemplateApply("autumn", "en", null, seed.Segment.Id), "host", default);

        var asset = await seed.Db.MarketingAssets.SingleAsync(a => a.Id == applied.AssetId);
        Assert.Null(asset.PropertyId);
        Assert.Equal("Autumn is waiting for you at Case Toscane", asset.Subject);
        Assert.Contains("Lucca and Viareggio", asset.Body);
        Assert.StartsWith(PublicSite, asset.Destination);
    }

    [Fact]
    public async Task Apply_ForAllHomesWithTheFlagOff_IsRefusedAsAMissingHome()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>(), flags: [FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingEmailTemplates]);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => studio.ApplyTemplateAsync(new HostScope(seed.OrgId),
            new TemplateApply("autumn", "it", null, seed.Segment.Id), "host", default));

        Assert.Equal("property_not_found", refused.Code);
    }

    [Fact]
    public async Task Apply_OnAnExistingEmail_IsANewVersionThatKeepsTheCoverAndRecordsTheEvent()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>());
        var scope = new HostScope(seed.OrgId);
        var first = await studio.ApplyTemplateAsync(scope, new TemplateApply("autumn", "it", seed.Property.Id, seed.Segment.Id), "host", default);
        var asset = await seed.Db.MarketingAssets.SingleAsync(a => a.Id == first.AssetId);
        asset.ContentJson = JsonSerializer.Serialize(MarketingStudio.CreativeOf(asset) with { MediaUrls = ["https://cdn.example.org/villa/2.jpg"] },
            JsonSerializerOptions.Web);
        await seed.Db.SaveChangesAsync();
        var festival = new LocalEvent("Lucca Comics", new DateOnly(2026, 10, 30), "https://www.luccacomicsandgames.com", "Fumetti", MarketingStudio.RecurringConfidence);

        var changed = await studio.ApplyTemplateAsync(scope, new TemplateApply("local-event", "it", SourceEvent: festival, AssetId: asset.Id, BaseRevision: 1),
            "host", default);

        Assert.Equal(2, changed.Revision);
        Assert.Equal("Lucca Comics a Lucca: vieni con noi", changed.Subject);
        Assert.Contains("ottobre 2026", changed.Body);
        Assert.DoesNotContain("30 ottobre", changed.Body);
        var stored = await seed.Db.MarketingAssets.SingleAsync(a => a.Id == asset.Id);
        Assert.Equal("local-event", stored.TemplateKey);
        Assert.Equal(["https://cdn.example.org/villa/2.jpg"], MarketingStudio.CreativeOf(stored).Media);
        Assert.NotNull(stored.SourceEventJson);
        Assert.Equal(2, await seed.Db.MarketingAssetRevisions.CountAsync(r => r.AssetId == asset.Id && r.Source == MarketingStudio.RevisionSources.Template));

        var stale = await Assert.ThrowsAsync<DomainConflictException>(() => studio.ApplyTemplateAsync(scope,
            new TemplateApply("autumn", "it", AssetId: asset.Id, BaseRevision: 1), "host", default));
        Assert.Equal("marketing_asset_changed", stale.Code);
    }

    [Fact]
    public async Task ApplyTemplateAsync_ApprovedCampaign_TheCampaignTakesTheNewVersion()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = Studio(seed, Mock.Of<IAiProvider>());
        var scope = new HostScope(seed.OrgId);
        var first = await studio.ApplyTemplateAsync(scope, new TemplateApply("autumn", "it", seed.Property.Id, seed.Segment.Id), "host", default);
        var campaign = new Campaign { OrgId = seed.OrgId, SegmentId = seed.Segment.Id, PropertyId = seed.Property.Id, Subject = "s", Body = "b", Status = CampaignStatus.Approved };
        seed.Db.Add(campaign);
        (await seed.Db.MarketingAssets.SingleAsync(a => a.Id == first.AssetId)).CampaignId = campaign.Id;
        await seed.Db.SaveChangesAsync();

        var applied = await studio.ApplyTemplateAsync(scope, new TemplateApply("winter", "it", AssetId: first.AssetId), "host", default);

        Assert.Equal(campaign.Id, applied.CampaignId);
        Assert.Equal((CampaignStatus.Approved, applied.Subject), (campaign.Status, campaign.Subject));
        Assert.NotEqual("b", campaign.Body);
    }

    [Fact]
    public async Task Preview_ShowsTheFactsStillToWriteByNameAndStoresNothing()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;

        var preview = await Studio(seed, Mock.Of<IAiProvider>()).PreviewTemplateAsync(new HostScope(seed.OrgId),
            new TemplateApply("last-minute", "it", seed.Property.Id, Variables: new() { ["discount"] = "20%" }), default);

        Assert.Equal("Last minute a Villa Aurora: 20% di sconto", preview.Subject);
        Assert.Contains("[notti minime]", preview.Html);
        Assert.Contains(Cover, preview.Html);
        Assert.Empty(seed.Db.MarketingAssets);
    }

    [Fact]
    public async Task Propose_WritesInTheRequestedLanguageRetryingOnceWhenTheModelDrifts()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var ai = MarketingContentStudioTests.Ai(TemplateJson("Weekend at {{property_name}}", EnglishBody), TemplateJson("Un weekend a {{property_name}}", ItalianBody));
        var studio = Studio(seed, ai.Object);

        var proposal = await studio.ProposeTemplateAsync(new HostScope(seed.OrgId),
            new TemplateProposalRequest("it", MarketingTemplateThemes.Offer, "Un weekend benessere con sconto"), default);

        Assert.Equal("Un weekend a {{property_name}}", proposal.Content.Subject);
        Assert.Equal("Weekend benessere", proposal.Name);
        Assert.Equal(["discount"], MarketingTemplateVariables.InputsOf(proposal.Content));
        Assert.Empty(seed.Db.MarketingTemplates);
        ai.Verify(a => a.GenerateAsync(It.Is<AiRequest>(r => r.SystemPrompt!.Contains("only in Italian")), It.IsAny<AiModelTier>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Propose_RefusesAnAnswerInTheWrongLanguageOrWithUnknownFieldsAndAHostOfSomeHomes()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var request = new TemplateProposalRequest("it", MarketingTemplateThemes.Offer, "Un weekend benessere con sconto");
        var english = Studio(seed, MarketingContentStudioTests.Ai(TemplateJson("Weekend", EnglishBody), TemplateJson("Weekend", EnglishBody)).Object);
        var unknown = Studio(seed, MarketingContentStudioTests.Ai(TemplateJson("Ciao {{first_name}}", ItalianBody)).Object);

        Assert.Equal("marketing_ai_invalid",
            (await Assert.ThrowsAsync<DomainRuleException>(() => english.ProposeTemplateAsync(new HostScope(seed.OrgId), request, default))).Code);
        Assert.Equal("marketing_ai_invalid",
            (await Assert.ThrowsAsync<DomainRuleException>(() => unknown.ProposeTemplateAsync(new HostScope(seed.OrgId), request, default))).Code);
        Assert.Equal(MarketingScope.OrgWideOnly, (await Assert.ThrowsAsync<DomainForbiddenException>(() =>
            english.ProposeTemplateAsync(new HostScope(seed.OrgId, OwnerId: "host"), request, default))).Code);
    }
}
