using Casazen.Core.Assistant;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit.Services;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Assistant;

public class HouseGuideKnowledgeServiceTests
{
    private const string User = "auth0|host";

    private static readonly Guid Org = Guid.Parse("11111111-aaaa-4aaa-8aaa-000000000011");
    private static readonly Guid OtherOrg = Guid.Parse("22222222-bbbb-4bbb-8bbb-000000000022");

    private static readonly GuestHouseGuide Guide = new()
    {
        CheckInHours = "Arrivo dalle 14:00 alle 20:00",
        Parking = "Posto auto nel cortile",
        Access = "Codice del portone 4821",
        Wifi = "Rete Trullo, password Segreta-2026",
    };

    [Fact]
    public async Task GetViewAsync_FlagOff_ShowsNeitherTheGuideNorConflicts()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, Guide);

        var view = await AssistantTestKit.Knowledge(db, flags: new TestFeatureFlags()).GetViewAsync(Org, property.Id, "it");

        Assert.Empty(view.GuideFacts ?? []);
        Assert.Empty(view.Conflicts ?? []);
    }

    [Fact]
    public async Task GetViewAsync_FlagOn_ShowsTheGuideFactsAndWhereTheyDisagreeWithTheListing()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, Guide);

        var view = await AssistantTestKit.Knowledge(db, flags: GuideOn()).GetViewAsync(Org, property.Id, "it");

        Assert.Contains(view.GuideFacts!, fact => fact.Topic == KnowledgeTopic.CheckIn && fact.Text.Contains("14:00", StringComparison.Ordinal));
        Assert.Contains(view.GuideFacts!, fact => fact.Topic == KnowledgeTopic.Parking);
        Assert.DoesNotContain(view.GuideFacts!, fact => fact.Text.Contains("4821", StringComparison.Ordinal) || fact.Text.Contains("Segreta", StringComparison.Ordinal));
        var conflict = Assert.Single(view.Conflicts!);
        Assert.Equal(KnowledgeConflicts.CheckInTime, conflict.Code);
        Assert.Equal("Arrivo dalle 15:00 alle 20:00", conflict.GuideProposal);
        Assert.Equal(new TimeOnly(14, 0), conflict.ListingProposal);
    }

    [Fact]
    public async Task RetrieveAsync_FlagOn_GivesTheGuideFactsOfTheAskedTopics_WithTheirSource()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, Guide);

        var facts = await AssistantTestKit.Knowledge(db, flags: GuideOn()).RetrieveAsync(Org, property.Id, [KnowledgeTopic.Parking], "it");

        var fromGuide = Assert.Single(facts, fact => fact.FromGuide);
        Assert.Equal("guide:parking", fromGuide.SourceRef);
        Assert.Contains("Posto auto nel cortile", fromGuide.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrieveAsync_FlagOff_LeavesTheGuideOut()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, Guide);

        var facts = await AssistantTestKit.Knowledge(db, flags: new TestFeatureFlags()).RetrieveAsync(Org, property.Id, [KnowledgeTopic.Parking], "it");

        Assert.DoesNotContain(facts, fact => fact.FromGuide);
    }

    [Fact]
    public async Task ResolveConflictAsync_KeepingTheGuide_WritesItsTimeOnTheListing_AndGrowsTheVersion()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, Guide);
        var before = (await AssistantTestKit.Rules(db).GetAsync(Org)).InstructionVersion;
        var properties = new Mock<IPropertyService>();
        properties.Setup(p => p.GetPropertyRecordAsync(property.Id)).ReturnsAsync(property);
        properties.Setup(p => p.UpdatePropertyAsync(It.IsAny<Property>())).ReturnsAsync((Property p) => p);

        await AssistantTestKit.Knowledge(db, flags: GuideOn(), properties: properties.Object)
            .ResolveConflictAsync(Org, property.Id, KnowledgeConflicts.CheckInTime, KnowledgeSide.Guide, User);

        properties.Verify(p => p.UpdatePropertyAsync(It.Is<Property>(saved => saved.CheckInFrom == new TimeOnly(14, 0))), Times.Once);
        Assert.Equal(before + 1, (await AssistantTestKit.Rules(db).GetAsync(Org)).InstructionVersion);
    }

    [Fact]
    public async Task ResolveConflictAsync_AConflictThatIsNotThere_IsNotFound()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, Guide);

        var error = await Assert.ThrowsAsync<NotFoundException>(() => AssistantTestKit.Knowledge(db, flags: GuideOn())
            .ResolveConflictAsync(Org, property.Id, KnowledgeConflicts.CheckOutTime, KnowledgeSide.Guide, User));

        Assert.Equal(Casazen.Infrastructure.Services.AssistantKnowledgeService.ConflictNotFoundCode, error.Code);
    }

    [Fact]
    public async Task ResolveConflictAsync_AParkingConflict_HasNoProposalToApply()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, new GuestHouseGuide { Parking = "Parcheggio a pagamento, 15 euro al giorno" }, p => p.Amenities = [PropertyAmenity.FreeParking]);

        await Assert.ThrowsAsync<DomainRuleException>(() => AssistantTestKit.Knowledge(db, flags: GuideOn())
            .ResolveConflictAsync(Org, property.Id, KnowledgeConflicts.ParkingCost, KnowledgeSide.Listing, User));
    }

    [Fact]
    public async Task ConflictsAsync_APropertyOfAnotherOrganization_IsNotFound()
    {
        await using var db = AssistantTestKit.NewDb();
        var property = await PropertyWithGuideAsync(db, Guide);

        await Assert.ThrowsAsync<NotFoundException>(() => AssistantTestKit.Knowledge(db, flags: GuideOn()).ConflictsAsync(OtherOrg, property.Id));
    }

    private static TestFeatureFlags GuideOn() => new(FeatureFlags.MessageAssistant, FeatureFlags.AssistantHouseGuideKnowledge);

    private static async Task<Property> PropertyWithGuideAsync(AppDbContext db, GuestHouseGuide guide, Action<Property>? configure = null)
    {
        var property = await AssistantTestKit.AddPropertyAsync(db, Org, configure: p =>
        {
            p.CheckInFrom = new TimeOnly(15, 0);
            p.CheckInTo = new TimeOnly(20, 0);
            p.CheckOutBy = new TimeOnly(10, 0);
            configure?.Invoke(p);
        });
        property.GuestHouseGuideJson = AssistantTestKit.Guides.Protect(property.Id, guide);
        db.Properties.Update(property);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return property;
    }
}
