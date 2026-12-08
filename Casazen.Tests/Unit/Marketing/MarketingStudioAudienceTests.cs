using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingStudioAudienceTests
{
    [Fact]
    public async Task ManualPropertyEmailLinksToTheSameTrackedDestination()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = new OrgEntity { Name = "Host" };
        var property = new Property { OrgId = org.Id, OwnerId = "host", Name = "Villa" };
        var segment = new GuestSegment { OrgId = org.Id, Name = "Guests", ConditionJson = "{}" };
        db.AddRange(org, property, segment, new MarketingStudioSettings
        {
            OrgId = org.Id,
            PropertyUrlsJson = JsonSerializer.Serialize(new Dictionary<Guid, string> { [property.Id] = "https://villa.example" })
        });
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["App:ApiBaseUrl"] = "https://api.example" }).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(db, Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        var studio = new MarketingStudio(db, Mock.Of<IAiProvider>(), Mock.Of<IWebSearchClient>(), null!,
            new MarketingAiQuota(db, config, TimeProvider.System), config, campaigns, TimeProvider.System, null!);
        var draft = await studio.CreatePropertyDraftAsync(new HostScope(org.Id), property.Id, segment.Id, "Soggiorno", "<p>Novità</p>", false, default);
        var asset = await db.MarketingAssets.SingleAsync(a => a.CampaignId == draft.Id);
        Assert.Equal("https://villa.example", asset.Destination);
        Assert.Contains($"https://api.example/api/marketing/visit/{asset.Id:D}", draft.Body);
        Assert.Equal(CampaignStatus.Draft, draft.Status);
    }

    [Theory]
    [InlineData("it", "Scopri la struttura")]
    [InlineData("en", "Discover the property")]
    [InlineData("de", "Unterkunft entdecken")]
    public async Task ManualPropertyEmail_LabelsTheLinkInTheLanguageOfTheAccount(string language, string label)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = new OrgEntity { Name = "Host", DefaultLanguage = language };
        var property = new Property { OrgId = org.Id, OwnerId = "host", Name = "Villa" };
        var segment = new GuestSegment { OrgId = org.Id, Name = "Guests", ConditionJson = "{}" };
        db.AddRange(org, property, segment, new MarketingStudioSettings
        {
            OrgId = org.Id,
            PropertyUrlsJson = JsonSerializer.Serialize(new Dictionary<Guid, string> { [property.Id] = "https://villa.example" })
        });
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["App:ApiBaseUrl"] = "https://api.example" }).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(db, Mock.Of<Casazen.Infrastructure.External.IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        var studio = new MarketingStudio(db, Mock.Of<IAiProvider>(), Mock.Of<IWebSearchClient>(), null!,
            new MarketingAiQuota(db, config, TimeProvider.System), config, campaigns, TimeProvider.System, null!);

        var draft = await studio.CreatePropertyDraftAsync(new HostScope(org.Id), property.Id, segment.Id, "Soggiorno", "<p>Offerta</p>", false, default);

        Assert.Contains($">{label}</a>", draft.Body);
    }

    [Fact]
    public async Task StudioUsesOnlyPropertyAndEditorialInputsAndKeepsAssetsInScope()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = new OrgEntity { Name = "Host", Slug = "host" };
        var property = new Property { OrgId = org.Id, OwnerId = "host", Name = "Casa", City = "Lugano", Country = "CH" };
        var segment = new GuestSegment { OrgId = org.Id, Name = "Privato", ConditionJson = "{}" };
        db.AddRange(org, property, segment, new MarketingStudioSettings
        {
            OrgId = org.Id,
            Voice = "Informale",
            PropertyUrlsJson = JsonSerializer.Serialize(new Dictionary<Guid, string> { [property.Id] = "https://villa.example.org" })
        });
        await db.SaveChangesAsync();
        AiRequest? sent = null;
        var provider = new Mock<IAiProvider>();
        provider.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult("""{"subject":"Musica","body":"La aspettiamo","keywords":"","audience":"","budget":""}""", 1, 1, AiModelTier.Standard, false));
        var config = new ConfigurationBuilder().Build();
        var studio = new MarketingStudio(db, provider.Object, Mock.Of<IWebSearchClient>(), null!,
            new MarketingAiQuota(db, config, TimeProvider.System), config, Mock.Of<ICampaignService>(), TimeProvider.System, null!);
        var brief = new StudioBrief(property.Id, segment.Id, "email", "Invito al festival");
        await Assert.ThrowsAsync<DomainRuleException>(() => studio.GenerateAsync(new HostScope(Guid.NewGuid()), brief, default));
        var asset = await studio.GenerateAsync(new HostScope(org.Id), brief, default);
        Assert.Null(asset.ApprovedAt);
        Assert.Null(asset.CampaignId);
        Assert.True(asset.ExternalDestination);
        Assert.Contains(segment.Name, sent!.Prompt);
        Assert.Contains(property.City, sent.Prompt);
        Assert.Empty(await studio.Assets(new HostScope(Guid.NewGuid())).ToListAsync());
        Assert.Empty(await studio.Assets(new HostScope(org.Id, OwnerId: "other")).ToListAsync());
    }
}
