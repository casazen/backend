using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderActionsTests
{
    [Theory]
    [InlineData("Per quale casa? Dimmelo e procedo.", "alza i prezzi del 10%", ActionAnswer.Ask)]
    [InlineData("Per quante persone?", "prenota per Ginevra Quaranta", ActionAnswer.Ask)]
    [InlineData("Chi arriva domani?", "chi arriva domani?", ActionAnswer.Ask)]
    [InlineData("Chi arriva domani? Arrivano due ospiti a Casa Navigli.", "chi arriva domani?", ActionAnswer.Done)]
    [InlineData("Who arrives tomorrow? Two guests at Casa Navigli.", "Who arrives tomorrow", ActionAnswer.Done)]
    [InlineData("Domani arrivano due ospiti. Serve altro?", "chi arriva domani?", ActionAnswer.Done)]
    [InlineData("Le trovi in /app/bookings?status=confirmed e nel calendario", "dove vedo le prenotazioni confermate", ActionAnswer.Done)]
    public void InWords_AQuestionAtTheStart_IsAskedUnlessItIsTheirOwnBeforeItsAnswer(string plain, string wrote, string status)
    {
        var answer = BuilderActions.InWords(plain, wrote);

        Assert.Equal(status, answer.GetProperty("status").GetString());
        Assert.Equal(plain, status == ActionAnswer.Ask ? answer.GetProperty("question").GetProperty("text").GetString() : answer.GetProperty("text").GetString());
    }
}
