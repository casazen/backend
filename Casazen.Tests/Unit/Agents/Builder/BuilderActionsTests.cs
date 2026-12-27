using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderActionsTests
{
    [Theory]
    [InlineData("Per quale casa? Dimmelo e procedo.", "alza i prezzi del 10%", false, ActionAnswer.Ask)]
    [InlineData("Per quante persone?", "prenota per Ginevra Quaranta", false, ActionAnswer.Ask)]
    [InlineData("Chi arriva domani?", "chi arriva domani?", true, ActionAnswer.Ask)]
    [InlineData("Chi arriva domani? Arrivano due ospiti a Casa Navigli.", "chi arriva domani?", true, ActionAnswer.Done)]
    [InlineData("Who arrives tomorrow? Two guests at Casa Navigli.", "Who arrives tomorrow", true, ActionAnswer.Done)]
    [InlineData("Domani arrivano due ospiti. Serve altro?", "chi arriva domani?", true, ActionAnswer.Done)]
    [InlineData("Le trovi in /app/bookings?status=confirmed e nel calendario", "dove vedo le prenotazioni confermate", false, ActionAnswer.Done)]
    [InlineData("Cerchi le pulizie di domani? Eccole: Casa Navigli alle 11, Casa Brera alle 15.", "pulizie domani", true, ActionAnswer.Done)]
    [InlineData("Do you mean tomorrow's cleanings? Here they are:\n- Casa Navigli\n- Casa Brera", "cleanings tomorrow", true, ActionAnswer.Done)]
    [InlineData("Cerchi le pulizie di domani? Eccole: Casa Navigli alle 11, Casa Brera alle 15.", "pulizie domani", false, ActionAnswer.Ask)]
    [InlineData("Cerchi le pulizie di domani? Dimmelo e te le mostro.", "pulizie domani", true, ActionAnswer.Ask)]
    [InlineData("Quale prenotazione? Ne ho trovate 2: Quaranta dal 3 al 5 maggio e La Rocca dal 7 al 9.", "sposta la prenotazione", true, ActionAnswer.Ask)]
    [InlineData("Per quale casa? Scegli tra: Casa Navigli, Casa Brera.", "chi pulisce domani", true, ActionAnswer.Ask)]
    [InlineData("Intendi Casa Navigli o Casa Brera? Ne ho trovate 2.", "chi pulisce domani", true, ActionAnswer.Ask)]
    [InlineData("Could you tell me which booking you mean? I found 3: one in May and two in June.", "move the booking", true, ActionAnswer.Ask)]
    [InlineData("Do you mean today or tomorrow? I found 2 cleanings.", "cleanings", true, ActionAnswer.Ask)]
    public void InWords_AQuestionAtTheStart_IsAskedUnlessItsAnswerComesWithIt(string plain, string wrote, bool looked, string status)
    {
        var answer = BuilderActions.InWords(plain, wrote, looked);

        Assert.Equal(status, answer.GetProperty("status").GetString());
        Assert.Equal(plain, status == ActionAnswer.Ask ? answer.GetProperty("question").GetProperty("text").GetString() : answer.GetProperty("text").GetString());
    }
}
