using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public class GuestExtrasDraftsTests
{
    [Fact]
    public async Task DraftAsync_ProviderAnswer_KeepsOnlyValidNewExtras()
    {
        AiRequest? sent = null;
        var ai = Provider("""
            Ecco: {"extras":[
              {"name":"Kit di benvenuto","description":"Già presente","price":15,"pricing":"fixed","calendar":"none"},
              {"name":"Cesto di frutta","description":"Frutta di stagione all’arrivo.","price":12.5,"pricing":"fixed","calendar":"none","duringStay":false},
              {"name":"Gratis","price":0,"pricing":"fixed"},
              {"name":"Check-out alle 14","description":"Partenza più tardi.","price":25,"pricing":"fixed","calendar":"lateCheckOut"},
              {"name":"Biciclette","description":"Due bici per esplorare la zona.","price":10,"pricing":"perNight","calendar":"none","duringStay":true},
              {"name":"Quarto extra","price":5,"pricing":"perGuest"}
            ]}
            """, request => sent = request);

        var draft = await Build(ai).DraftAsync(Property(), ["kit di benvenuto "], "qualcosa per le famiglie", 0, CancellationToken.None);

        Assert.Equal("ai", draft.Source);
        Assert.Equal(new[] { "Cesto di frutta", "Check-out alle 14", "Biciclette" }, draft.Extras.Select(extra => extra.Name));
        Assert.Equal(12.5m, draft.Extras[0].Price);
        Assert.Equal(GuestHostExtraCalendar.LateCheckOut, draft.Extras[1].Calendar);
        Assert.Equal(GuestHostExtraPricing.PerNight, draft.Extras[2].Pricing);
        Assert.True(draft.Extras[2].DuringStay);
        Assert.Contains("kit di benvenuto", sent!.Prompt);
        Assert.Contains("Richiesta dell'host: qualcosa per le famiglie", sent.Prompt);
        Assert.DoesNotContain("Private Street", sent.Prompt);
    }

    [Fact]
    public async Task DraftAsync_OneMalformedExtra_KeepsTheOthersOfTheAnswer()
    {
        AiRequest? sent = null;
        var ai = Provider("""
            {"Extras":[
              {"name":"Cesto di frutta","price":12,"pricing":"perStay"},
              {"name":"Transfer","price":"trenta","pricing":"fixed"},
              {"Name":"Biciclette","Price":"10,50","Pricing":"PerNight","duringStay":"true"},
              {"name":"Colazione","price":8,"pricing":"perGuest","calendar":null}
            ]}
            """, request => sent = request);

        var draft = await Build(ai).DraftAsync(Property(), [], null, 7, CancellationToken.None);

        Assert.Equal("ai", draft.Source);
        Assert.Equal(new[] { "Biciclette", "Colazione" }, draft.Extras.Select(extra => extra.Name));
        Assert.Equal(10.5m, draft.Extras[0].Price);
        Assert.Equal(GuestHostExtraPricing.PerNight, draft.Extras[0].Pricing);
        Assert.True(draft.Extras[0].DuringStay);
        Assert.Equal(GuestHostExtraCalendar.None, draft.Extras[1].Calendar);
        Assert.InRange(sent!.Temperature!.Value, 0, 1);
    }

    [Fact]
    public async Task DraftAsync_AnswerThatIsNotJson_ProposesTheUsualExtrasThatAreMissing()
    {
        var draft = await Build(Provider("Non so")).DraftAsync(Property(), ["Check-in anticipato"], null, 0, CancellationToken.None);

        Assert.Equal("property", draft.Source);
        Assert.Equal(new[] { "Check-out posticipato", "Pulizia durante il soggiorno", "Kit di benvenuto" }, draft.Extras.Select(extra => extra.Name));
        Assert.All(draft.Extras, extra => Assert.InRange(extra.Price, 0.5m, 10_000m));
    }

    [Fact]
    public async Task DraftAsync_ProviderFailureOnANewAttempt_ProposesOtherExtras()
    {
        var ai = new Mock<IAiProvider>();
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException());
        var service = Build(ai.Object);

        var first = await service.DraftAsync(Property(), [], null, 0, CancellationToken.None);
        var second = await service.DraftAsync(Property(), [], null, 1, CancellationToken.None);

        Assert.Equal(new[] { "Check-in anticipato", "Check-out posticipato", "Pulizia durante il soggiorno" }, first.Extras.Select(extra => extra.Name));
        Assert.Equal(new[] { "Kit di benvenuto", "Soggiorno con animale", "Check-in anticipato" }, second.Extras.Select(extra => extra.Name));
    }

    [Fact]
    public async Task DraftAsync_EveryUsualExtraAlreadyOffered_ProposesNothing()
    {
        var existing = new[] { "Check-in anticipato", "Check-out posticipato", "Pulizia durante il soggiorno", "Kit di benvenuto", "Soggiorno con animale" };

        var draft = await Build(Provider("{}")).DraftAsync(Property(), existing, null, 0, CancellationToken.None);

        Assert.Empty(draft.Extras);
    }

    private static IAiProvider Provider(string content, Action<AiRequest>? capture = null)
    {
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.Setup(provider => provider.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, "ask-extras-draft", It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => capture?.Invoke(request))
            .ReturnsAsync(new AiGenerationResult(content, 10, 10, AiModelTier.Standard, FromCache: false));
        return ai.Object;
    }

    private static GuestExtrasDrafts Build(IAiProvider ai) => new(ai, NullLogger<GuestExtrasDrafts>.Instance);

    private static Property Property() => new()
    {
        Name = "Test property private name",
        Address = "Private Street",
        MaxGuests = 4,
        PetsPolicy = PetsPolicy.OnRequest,
    };
}
