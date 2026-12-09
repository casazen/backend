using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingScopeTests
{
    [Fact]
    public void RequireOrgWide_WholeOrg_Passes()
    {
        MarketingScope.RequireOrgWide(new HostScope(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("owner", null)]
    [InlineData(null, "collaborator")]
    public void RequireOrgWide_RestrictedScope_IsForbiddenWithItsCode(string? ownerId, string? grantedTo)
    {
        var refused = Assert.Throws<DomainForbiddenException>(() =>
            MarketingScope.RequireOrgWide(new HostScope(Guid.NewGuid(), OwnerId: ownerId, GrantedToUserId: grantedTo)));

        Assert.Equal("marketing_org_wide_only", refused.Code);
        Assert.Equal("marketing_org_wide_only", refused.MessageKey);
    }

    [Fact]
    public async Task Assets_ContentForAllHomes_IsSeenOnlyByTheWholeOrg()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = new OrgEntity { Name = "Host", Slug = "host" };
        var mine = new Property { OrgId = org.Id, OwnerId = "host", Name = "Casa" };
        var theirs = new Property { OrgId = org.Id, OwnerId = "other", Name = "Villa" };
        var forMine = new MarketingAsset { OrgId = org.Id, PropertyId = mine.Id, Channel = "email" };
        var forTheirs = new MarketingAsset { OrgId = org.Id, PropertyId = theirs.Id, Channel = "email" };
        var forAll = new MarketingAsset { OrgId = org.Id, PropertyId = null, Channel = "email" };
        var dismissed = new MarketingAsset { OrgId = org.Id, PropertyId = null, Channel = "email", DismissedAt = DateTime.UtcNow };
        db.AddRange(org, mine, theirs, forMine, forTheirs, forAll, dismissed);
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().Build();
        var studio = new MarketingStudio(db, Mock.Of<IAiProvider>(), Mock.Of<IWebSearchClient>(), null!,
            new MarketingAiQuota(db, config, TimeProvider.System), config, Mock.Of<ICampaignService>(), TimeProvider.System, null!);

        var orgWide = await studio.Assets(new HostScope(org.Id)).Select(a => a.Id).ToListAsync();
        var owner = await studio.Assets(new HostScope(org.Id, OwnerId: "host")).Select(a => a.Id).ToListAsync();

        Assert.Equal(new[] { forMine.Id, forTheirs.Id, forAll.Id }.Order(), orgWide.Order());
        Assert.Equal([forMine.Id], owner);
        Assert.Empty(await studio.Assets(new HostScope(Guid.NewGuid())).ToListAsync());
    }

    [Fact]
    public async Task UpdateContent_ContentForAllHomes_IsSavedForTheWholeOrgAndHiddenFromAHostOfOwnHomesOnly()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var studio = MarketingContentStudioTests.Studio(seed.Db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes);
        var creative = new MarketingCreative(Body: "Le nostre case");
        var asset = new MarketingAsset
        {
            OrgId = seed.OrgId,
            PropertyId = null,
            Channel = MarketingChannels.Instagram,
            Subject = "Tutte le case",
            Body = creative.Body,
            ContentJson = System.Text.Json.JsonSerializer.Serialize(creative, MarketingStudio.Json),
            Revision = 1,
        };
        seed.Db.Add(asset);
        await seed.Db.SaveChangesAsync();

        await studio.UpdateContentAsync(new HostScope(seed.OrgId), asset.Id,
            new ContentEdit("Tutte le case", creative with { Body = "Nuovo testo" }), "host", default);

        Assert.Equal("Nuovo testo", (await seed.Db.MarketingAssets.AsNoTracking().SingleAsync(a => a.Id == asset.Id)).Body);
        Assert.False(await studio.Assets(new HostScope(seed.OrgId, OwnerId: "collaboratore")).AnyAsync(a => a.Id == asset.Id));
    }
}
