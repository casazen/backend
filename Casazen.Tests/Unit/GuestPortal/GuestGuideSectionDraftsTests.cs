using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public class GuestGuideSectionDraftsTests
{
    [Fact]
    public async Task DraftAsync_ArrivalWithProvider_UsesTheFactsAndTheHostRequestButNoPrivateDetails()
    {
        AiRequest? sent = null;
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, "ask-guide-draft:arrival", It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult("  Benvenuto! Il check-in è dalle 15:00.  ", 10, 10, AiModelTier.Standard, FromCache: false));

        var draft = await Build(ai.Object).DraftAsync(Property(), "arrival", "più breve", attempt: 0, CancellationToken.None);

        Assert.Equal(new GuideSectionDraft("arrival", "Benvenuto! Il check-in è dalle 15:00.", "ai"), draft);
        Assert.NotNull(sent);
        Assert.Contains("15:00", sent!.Prompt);
        Assert.Contains("Parcheggio gratuito", sent.Prompt);
        Assert.Contains("Richiesta dell'host: più breve", sent.Prompt);
        Assert.DoesNotContain("Test property private name", sent.Prompt);
        Assert.DoesNotContain("Private Street", sent.Prompt);
        Assert.DoesNotContain("private-guide-content", sent.Prompt);
        Assert.Contains("Non inventare", sent.SystemPrompt);
    }

    [Fact]
    public async Task DraftAsync_NewAttempt_AsksForADifferentWording()
    {
        var temperatures = new List<double?>();
        var ai = new Mock<IAiProvider>();
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => temperatures.Add(request.Temperature))
            .ReturnsAsync(new AiGenerationResult("Testo", 1, 1, AiModelTier.Standard, FromCache: false));
        var service = Build(ai.Object);

        await service.DraftAsync(Property(), "departure", null, attempt: 0, CancellationToken.None);
        await service.DraftAsync(Property(), "departure", null, attempt: 2, CancellationToken.None);

        Assert.True(temperatures[1] > temperatures[0]);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "   ")]
    public async Task DraftAsync_ProviderWithoutText_ComposesTheDraftFromTheProperty(bool configured, string content)
    {
        var ai = new Mock<IAiProvider>();
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult(content, 0, 0, AiModelTier.Standard, FromCache: false, ProviderConfigured: configured));

        var draft = await Build(ai.Object).DraftAsync(Property(), "arrival", null, 0, CancellationToken.None);

        Assert.Equal("property", draft!.Source);
        Assert.Contains("dalle 15:00 alle 20:30", draft.Text);
        Assert.Contains("check-in autonomo", draft.Text);
        Assert.Contains("parcheggio gratuito", draft.Text);
        Assert.DoesNotContain("Private Street", draft.Text);
    }

    [Fact]
    public async Task DraftAsync_ProviderFailure_ComposesTheDraftFromTheProperty()
    {
        var ai = new Mock<IAiProvider>();
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AiBudgetExceededException());

        var draft = await Build(ai.Object).DraftAsync(new Property(), "parking", null, 0, CancellationToken.None);

        Assert.Equal("property", draft!.Source);
        Assert.Contains("non è indicata", draft.Text);
    }

    [Fact]
    public async Task DraftAsync_ChatRepliesWithoutProvider_GiveTheHoursAndHowToAskTheHost()
    {
        var ai = new Mock<IAiProvider>();
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult("", 0, 0, AiModelTier.Standard, FromCache: false, ProviderConfigured: false));
        var service = Build(ai.Object);

        var checkIn = await service.DraftAsync(Property(), "checkInHours", null, 0, CancellationToken.None);
        var checkOut = await service.DraftAsync(new Property(), "checkOutHours", null, 0, CancellationToken.None);

        Assert.Equal("Il check-in è dalle 15:00 alle 20:30, ora locale. Se pensi di arrivare fuori orario, avvisa l’host nella chat del soggiorno.",
            checkIn!.Text);
        Assert.Equal("L’orario di partenza si concorda con l’host. Se vuoi partire più tardi, chiedilo all’host nella chat del soggiorno.", checkOut!.Text);
        Assert.True(checkOut.Text.Length <= 1000);
    }

    [Theory]
    [InlineData("access")]
    [InlineData("wifi")]
    [InlineData("contacts")]
    [InlineData("")]
    public async Task DraftAsync_SectionThatHoldsSecretsOrIsUnknown_IsNotDrafted(string section)
    {
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);

        Assert.Null(await Build(ai.Object).DraftAsync(Property(), section, null, 0, CancellationToken.None));
        Assert.False(GuestGuideSectionDrafts.IsSection(section));
        ai.VerifyNoOtherCalls();
    }

    private static GuestGuideSectionDrafts Build(IAiProvider ai) => new(ai,
        new GuestPortalSetupSuggestions(ai, Mock.Of<IPublicPlaceResearch>(), new AiResponseCache(Options.Create(new AiCacheOptions())),
            NullLogger<GuestPortalSetupSuggestions>.Instance),
        NullLogger<GuestGuideSectionDrafts>.Instance);

    private static Property Property() => new()
    {
        Name = "Test property private name",
        Address = "Private Street",
        GuestHouseGuideJson = "private-guide-content",
        CheckInFrom = new TimeOnly(15, 0),
        CheckInTo = new TimeOnly(20, 30),
        CheckOutBy = new TimeOnly(10, 0),
        Amenities = [PropertyAmenity.WiFi, PropertyAmenity.FreeParking, PropertyAmenity.SelfCheckIn],
    };
}
