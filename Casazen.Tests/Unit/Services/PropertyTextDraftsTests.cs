using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class PropertyTextDraftsTests
{
    [Fact]
    public async Task DraftAsync_HouseRulesWithProvider_SendsThePoliciesAndTheRequestButNoPrivateDetails()
    {
        AiRequest? sent = null;
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, "ask-property-draft:houseRules", It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult("  Non si fuma.\nSilenzio dalle 22:00.  ", 10, 10, AiModelTier.Standard, FromCache: false));

        var draft = await Build(ai.Object).DraftAsync(Property(), "houseRules", "tono cordiale", 0, CancellationToken.None);

        Assert.Equal("ai", draft!.Source);
        Assert.Equal("Non si fuma.\nSilenzio dalle 22:00.", draft.Fields["houseRules"]);
        Assert.Contains("Non è consentito fumare", sent!.Prompt);
        Assert.Contains("22:00", sent.Prompt);
        Assert.Contains("Richiesta dell'host: tono cordiale", sent.Prompt);
        Assert.DoesNotContain("Private Street", sent.Prompt);
        Assert.DoesNotContain("Test property private name", sent.Prompt);
    }

    [Fact]
    public async Task DraftAsync_HouseRulesWithoutProvider_WritesOneRulePerStatedPolicy()
    {
        var ai = new Mock<IAiProvider>();
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AiBudgetExceededException());

        var draft = await Build(ai.Object).DraftAsync(Property(), "houseRules", null, 0, CancellationToken.None);

        Assert.Equal("property", draft!.Source);
        Assert.Equal(
            "Possono soggiornare al massimo 4 ospiti.\nCheck-in dalle 15:00, check-out entro le 10:00.\nOre di silenzio dalle 22:00 alle 08:00.\n" +
            "Non è consentito fumare nell’alloggio.\nAnimali ammessi su richiesta: chiedi all’host prima di prenotare.\n" +
            "Non sono consentite feste o eventi.\nRispetta l’alloggio e i vicini; per qualsiasi dubbio scrivi all’host.",
            draft.Fields["houseRules"]);
        Assert.True(draft.Fields["houseRules"].Length <= 1000);
    }

    [Fact]
    public async Task DraftAsync_ListingWithTheAi_ReturnsTitleAndDescriptionAndPassesTheRequest()
    {
        var listing = new Mock<IPropertyListingTextService>(MockBehavior.Strict);
        listing.Setup(service => service.SuggestForRequestAsync(It.IsAny<Property>(), "più breve", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListingTextSuggestion(true, null, "Bilocale luminoso a Como", "Testo.", new ListingTextBasis(0, "Como", "CO", "Lombardia", 0, 2)));

        var draft = await Build(Mock.Of<IAiProvider>(), listing.Object).DraftAsync(Property(), "listing", "più breve", 1, CancellationToken.None);

        Assert.Equal("ai", draft!.Source);
        Assert.Equal("Bilocale luminoso a Como", draft.Fields["listingTitle"]);
        Assert.Equal("Testo.", draft.Fields["description"]);
    }

    [Fact]
    public async Task DraftAsync_ListingWithoutTheAi_ComposesAShortTitleAndADescriptionFromTheData()
    {
        var listing = new Mock<IPropertyListingTextService>();
        listing.Setup(service => service.SuggestForRequestAsync(It.IsAny<Property>(), null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListingTextSuggestion(false, AiSuggestionFallbackReasons.AiNotConfigured, null, null, new ListingTextBasis(0, null, null, null, 0, 0)));
        var property = Property();
        property.City = "Bellagio sul lago di Como con un nome di comune molto lungo";

        var draft = await Build(Mock.Of<IAiProvider>(), listing.Object).DraftAsync(property, "listing", null, 0, CancellationToken.None);

        Assert.Equal("property", draft!.Source);
        Assert.True(draft.Fields["listingTitle"].Length <= PropertyHouseRules.ListingTitleMaxLength);
        Assert.StartsWith("Appartamento a Bellagio", draft.Fields["listingTitle"]);
        Assert.StartsWith("Un appartamento a Bellagio", draft.Fields["description"]);
        Assert.Contains("wi-fi", draft.Fields["description"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Private Street", draft.Fields["description"]);
    }

    [Theory]
    [InlineData(AccommodationType.TrulloOrMasseria, 1, "Alberobello", "Alloggio ad Alberobello per 1 ospite", "Un alloggio ad Alberobello per 1 ospite")]
    [InlineData(AccommodationType.LoftOrPenthouse, 0, "Milano", "Alloggio a Milano", "Un alloggio a Milano, con")]
    public async Task DraftAsync_ListingWithoutTheAi_NamesOnlyWhatTheDataSay(
        AccommodationType type, int maxGuests, string city, string title, string descriptionStart)
    {
        var listing = new Mock<IPropertyListingTextService>();
        listing.Setup(service => service.SuggestForRequestAsync(It.IsAny<Property>(), null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListingTextSuggestion(false, AiSuggestionFallbackReasons.AiNotConfigured, null, null, new ListingTextBasis(0, null, null, null, 0, 0)));
        var property = Property();
        property.AccommodationType = type;
        property.MaxGuests = maxGuests;
        property.City = city;

        var draft = await Build(Mock.Of<IAiProvider>(), listing.Object).DraftAsync(property, "listing", null, 0, CancellationToken.None);

        Assert.Equal(title, draft!.Fields["listingTitle"]);
        Assert.StartsWith(descriptionStart, draft.Fields["description"]);
        Assert.DoesNotContain(" 0 ospiti", draft.Fields["description"]);
    }

    [Fact]
    public async Task DraftAsync_ListingWhoseProviderFails_ComposesTheTextFromTheData()
    {
        var listing = new Mock<IPropertyListingTextService>();
        listing.Setup(service => service.SuggestForRequestAsync(It.IsAny<Property>(), null, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Text.Json.JsonException("not json"));

        var draft = await Build(Mock.Of<IAiProvider>(), listing.Object).DraftAsync(Property(), "listing", null, 0, CancellationToken.None);

        Assert.Equal("property", draft!.Source);
        Assert.Equal("Appartamento a Como per 4 ospiti", draft.Fields["listingTitle"]);
    }

    [Fact]
    public async Task DraftAsync_HouseRulesForOneGuestOnALateAttempt_UsesTheSingularAndATemperatureTheProvidersAccept()
    {
        AiRequest? sent = null;
        var ai = new Mock<IAiProvider>();
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult("", 0, 0, AiModelTier.Standard, FromCache: false, ProviderConfigured: false));
        var property = Property();
        property.MaxGuests = 1;

        var draft = await Build(ai.Object).DraftAsync(property, "houseRules", null, 20, CancellationToken.None);

        Assert.StartsWith("Possono soggiornare al massimo 1 ospite.\n", draft!.Fields["houseRules"]);
        Assert.InRange(sent!.Temperature!.Value, 0, 1);
    }

    [Theory]
    [InlineData("rules")]
    [InlineData("")]
    public async Task DraftAsync_UnknownKind_IsNotDrafted(string kind)
    {
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);

        Assert.Null(await Build(ai.Object).DraftAsync(Property(), kind, null, 0, CancellationToken.None));
        Assert.False(PropertyTextDrafts.IsKind(kind));
    }

    private static PropertyTextDrafts Build(IAiProvider ai, IPropertyListingTextService? listing = null) =>
        new(ai, listing ?? Mock.Of<IPropertyListingTextService>(), NullLogger<PropertyTextDrafts>.Instance);

    private static Property Property() => new()
    {
        Name = "Test property private name",
        Address = "Private Street",
        City = "Como",
        AccommodationType = AccommodationType.Apartment,
        MaxGuests = 4,
        Bedrooms = 2,
        Bathrooms = 1,
        CheckInFrom = new TimeOnly(15, 0),
        CheckOutBy = new TimeOnly(10, 0),
        QuietHoursFrom = new TimeOnly(22, 0),
        QuietHoursTo = new TimeOnly(8, 0),
        SmokingPolicy = SmokingPolicy.No,
        PetsPolicy = PetsPolicy.OnRequest,
        PartiesPolicy = PartiesPolicy.No,
        Amenities = [PropertyAmenity.WiFi, PropertyAmenity.Dishwasher],
    };
}
