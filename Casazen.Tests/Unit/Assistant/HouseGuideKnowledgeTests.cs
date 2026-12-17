using Casazen.Core.Assistant;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Assistant;

public sealed class HouseGuideKnowledgeTests
{
    [Fact]
    public void Build_ReadsTheGuideByTopic_AndNeverTheReservedSections()
    {
        var guide = new GuestHouseGuide
        {
            CheckInHours = "Dalle 16:00 alle 22:00",
            Arrival = "Citofono Rossi, secondo piano",
            CheckOutHours = "Entro le 10:00",
            Parking = "Parcheggio a pagamento in via Roma",
            House = "La lavatrice è in bagno",
            Contacts = "Scrivete in chat",
            LocalTips = "Forno Santoro all'angolo",
            Access = "Codice della cassetta 4821",
            Wifi = "Rete CasaRossi, password segreta",
        };

        var facts = HouseGuideKnowledgeBuilder.Build(guide, "it");

        Assert.Contains(facts, f => f.Topic == KnowledgeTopic.CheckIn && f.SourceField == HouseGuideFactSources.CheckInHours && f.Text.Contains("16:00", StringComparison.Ordinal));
        Assert.Contains(facts, f => f.Topic == KnowledgeTopic.CheckIn && f.SourceField == HouseGuideFactSources.Arrival);
        Assert.Contains(facts, f => f.Topic == KnowledgeTopic.CheckOut && f.SourceField == HouseGuideFactSources.CheckOutHours);
        Assert.Contains(facts, f => f.Topic == KnowledgeTopic.Parking);
        Assert.Contains(facts, f => f.Topic == KnowledgeTopic.HouseRules);
        Assert.Contains(facts, f => f.Topic == KnowledgeTopic.Contacts);
        Assert.Contains(facts, f => f.Topic == KnowledgeTopic.Directions);
        Assert.DoesNotContain(facts, f => f.Text.Contains("4821", StringComparison.Ordinal) || f.Text.Contains("password", StringComparison.OrdinalIgnoreCase));
        Assert.All(facts, f => Assert.True(HouseGuideFactSources.IsGuide(f.SourceField)));
    }

    [Fact]
    public void Build_NoGuide_IsNoFact()
    {
        Assert.Empty(HouseGuideKnowledgeBuilder.Build(null, "it"));
        Assert.Empty(HouseGuideKnowledgeBuilder.Build(new GuestHouseGuide(), "en"));
    }

    [Fact]
    public void Build_CustomSections_AreFaqs()
    {
        var guide = new GuestHouseGuide
        {
            Content = new GuestGuideContent([new GuestGuideSection(Guid.NewGuid(), "Raccolta differenziata", "Il vetro si porta il martedì")], []),
        };

        var fact = Assert.Single(HouseGuideKnowledgeBuilder.Build(guide, "it"));

        Assert.Equal(KnowledgeTopic.Faq, fact.Topic);
        Assert.Equal("Raccolta differenziata: Il vetro si porta il martedì", fact.Text);
    }

    [Fact]
    public void RetrievedFact_OfTheGuide_HasItsOwnSourceReference()
    {
        var fact = new RetrievedFact(KnowledgeTopic.CheckIn, "x", HouseGuideFactSources.CheckInHours, null, false);

        Assert.True(fact.FromGuide);
        Assert.Equal("guide:checkInHours", fact.SourceRef);
        Assert.Equal(AssistantPromptFact.GuideSource, AssistantPromptFact.SourceOf(fact));
        Assert.Equal("listing:checkOutBy", new RetrievedFact(KnowledgeTopic.CheckOut, "x", ListingFactSources.CheckOutBy, null, false).SourceRef);
    }

    [Fact]
    public void Detect_ADifferentCheckInTime_IsAConflict_WithAProposalForEachSide()
    {
        var property = Property(checkInFrom: new TimeOnly(15, 0), checkInTo: new TimeOnly(20, 0));

        var conflict = Assert.Single(KnowledgeConflicts.Detect(property, new GuestHouseGuide { CheckInHours = "Check-in dalle 16:00 alle 20:00" }));

        Assert.Equal(KnowledgeConflicts.CheckInTime, conflict.Code);
        Assert.Equal(KnowledgeTopic.CheckIn, conflict.Topic);
        Assert.Equal("15:00", conflict.ListingValue);
        Assert.Equal("checkInHours", conflict.GuideField);
        Assert.Equal("Check-in dalle 15:00 alle 20:00", conflict.GuideProposal);
        Assert.Equal(new TimeOnly(16, 0), conflict.ListingProposal);
    }

    [Theory]
    [InlineData("Dalle 15:00 alle 20:00")]
    [InlineData("Dalle 15.00")]
    [InlineData("Entro le 20:00")]
    [InlineData("Quando volete, scriveteci prima")]
    public void Detect_AGuideThatAgreesOrSaysNoTime_IsNoConflict(string text)
    {
        var property = Property(checkInFrom: new TimeOnly(15, 0), checkInTo: new TimeOnly(20, 0));

        Assert.Empty(KnowledgeConflicts.Detect(property, new GuestHouseGuide { CheckInHours = text }));
    }

    [Fact]
    public void Detect_ACheckOutTimeTheListingDoesNotHave_IsAConflict()
    {
        var property = Property(checkOutBy: new TimeOnly(10, 0));

        var conflict = Assert.Single(KnowledgeConflicts.Detect(property, new GuestHouseGuide { CheckOutHours = "Entro le 11:00, grazie" }));

        Assert.Equal(KnowledgeConflicts.CheckOutTime, conflict.Code);
        Assert.Equal("Entro le 10:00, grazie", conflict.GuideProposal);
        Assert.Equal(new TimeOnly(11, 0), conflict.ListingProposal);
        Assert.Empty(KnowledgeConflicts.Detect(property, new GuestHouseGuide { CheckOutHours = "Entro le 10:00; tardi fino alle 12:00 su richiesta" }));
    }

    [Theory]
    [InlineData(PropertyAmenity.FreeParking, "Parcheggio a pagamento, 10 euro al giorno", true)]
    [InlineData(PropertyAmenity.PaidParking, "Parcheggio gratuito in cortile", true)]
    [InlineData(PropertyAmenity.FreeParking, "Parcheggio gratuito in cortile", false)]
    [InlineData(PropertyAmenity.FreeParking, "Gratuito in strada, garage a pagamento", false)]
    public void Detect_ParkingFreeOrPaid_IsComparedWithTheListing(PropertyAmenity amenity, string text, bool conflict)
    {
        var property = Property();
        property.Amenities = [amenity];

        var found = KnowledgeConflicts.Detect(property, new GuestHouseGuide { Parking = text });

        Assert.Equal(conflict, found.Any(c => c.Code == KnowledgeConflicts.ParkingCost && c.GuideProposal is null && c.ListingProposal is null));
    }

    private static Property Property(TimeOnly? checkInFrom = null, TimeOnly? checkInTo = null, TimeOnly? checkOutBy = null) => new()
    {
        Name = "Casa Rossi",
        CheckInFrom = checkInFrom,
        CheckInTo = checkInTo,
        CheckOutBy = checkOutBy,
    };
}
