using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class GuestCourtesyTests
{
    [Theory]
    [InlineData("Grazie mille!", "it")]
    [InlineData("Grazie mille, a presto!", "it")]
    [InlineData("Perfetto, grazie 😊", "it")]
    [InlineData("Buonasera, vi ringraziamo di cuore per tutto.", "it")]
    [InlineData("Thank you so much!", "en")]
    [InlineData("Vielen Dank für alles", "de")]
    [InlineData("Merci beaucoup, à bientôt", "fr")]
    [InlineData("¡Muchas gracias!", "es")]
    public void OnlyThanks_IsUnderstoodWithoutTheAi(string text, string language) => Assert.Equal(language, GuestCourtesy.LanguageOf(text));

    [Theory]
    [InlineData("Grazie, possiamo restare una notte in più")]
    [InlineData("Grazie mille, il wifi non va")]
    [InlineData("Grazie?")]
    [InlineData("No grazie")]
    [InlineData("Grazie a voi, partiamo domani")]
    [InlineData("Thank you, one more night please")]
    [InlineData("Grazie, siamo in 5")]
    [InlineData("Buongiorno")]
    [InlineData("Ok")]
    [InlineData("谢谢")]
    [InlineData("")]
    [InlineData(null)]
    public void AnyOtherWord_IsForWhoCanUnderstandIt(string? text) => Assert.Null(GuestCourtesy.LanguageOf(text));
}
