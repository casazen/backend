using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentMemoryTextRulesTests
{
    [Theory]
    [InlineData("L'IBAN di Marco è IT60X0542811101000000123456", AgentMemoryGuard.Payment)]
    [InlineData("La carta di credito finisce con 4242", AgentMemoryGuard.Payment)]
    [InlineData("4242 4242 4242 4242 scade a maggio", AgentMemoryGuard.Payment)]
    [InlineData("Il codice fiscale è RSSMRA80A01H501U", AgentMemoryGuard.Document)]
    [InlineData("Il passaporto di Anna è YA1234567", AgentMemoryGuard.Document)]
    [InlineData("Marco risponde al 333 1234567", AgentMemoryGuard.Contact)]
    [InlineData("Scrivi a marco@example.com", AgentMemoryGuard.Contact)]
    [InlineData("La password del Wi-Fi è pippo", AgentMemoryGuard.Access)]
    [InlineData("Il codice della cassetta è 4821", AgentMemoryGuard.Access)]
    [InlineData("L'ospite è allergico alle noci", AgentMemoryGuard.Health)]
    [InlineData("Il cliente è in sedia a rotelle", AgentMemoryGuard.Health)]
    [InlineData("La famiglia è musulmana", AgentMemoryGuard.Sensitive)]
    public void Refuse_ForbiddenData_SaysWhy(string text, string reason) => Assert.Equal(reason, AgentMemoryGuard.Refuse(text));

    [Theory]
    [InlineData("Biancheria doppia per ogni soggiorno")]
    [InlineData("Il check-out è alle 11:00")]
    [InlineData("Le pulizie costano 60 €")]
    [InlineData("La domenica contatta prima Marco")]
    [InlineData("Chiedi il documento all'arrivo")]
    [InlineData("Le chiavi sono dal portiere")]
    [InlineData("Dopo le 21 proponi il self check-in")]
    [InlineData("In agosto minimo 5 notti")]
    public void Refuse_AnOrdinaryMemory_IsKept(string text) => Assert.Null(AgentMemoryGuard.Refuse(text));

    [Theory]
    [InlineData("Ricordati che Anna non lavora il lunedì", "Anna non lavora il lunedì")]
    [InlineData("ricorda che la domenica il check-out è alle 12.", "La domenica il check-out è alle 12")]
    [InlineData("Per favore, tieni presente che vogliamo biancheria doppia", "Vogliamo biancheria doppia")]
    [InlineData("Remember that Marco comes first on Sundays", "Marco comes first on Sundays")]
    [InlineData("D'ora in poi le pulizie le fa Lucia", "Le pulizie le fa Lucia")]
    [InlineData("Ricordati: niente feste", "Niente feste")]
    public void TryRead_SomethingToRemember_TakesItOut(string message, string expected)
    {
        Assert.True(AgentMemoryRequestText.TryRead(message, out var memory));
        Assert.Equal(expected, memory);
    }

    [Theory]
    [InlineData("Ricordati di chiamare Marco domani")]
    [InlineData("Ricorda a Marco di portare le chiavi")]
    [InlineData("Quante prenotazioni ho domani?")]
    [InlineData("Ricordati che")]
    [InlineData("")]
    [InlineData(null)]
    public void TryRead_SomethingToDoOrToAsk_IsNotAMemory(string? message) => Assert.False(AgentMemoryRequestText.TryRead(message, out _));

    [Theory]
    [InlineData("Buongiorno, c'è un parcheggio vicino?", GuestRequestTopics.Parking)]
    [InlineData("Can we do self check-in? We land late", GuestRequestTopics.SelfCheckIn)]
    [InlineData("Haben Sie ein Babybett?", GuestRequestTopics.Crib)]
    [InlineData("¿Podemos llevar a nuestro perro?", GuestRequestTopics.Pets)]
    [InlineData("Est-il possible de partir plus tard ?", GuestRequestTopics.LateCheckOut)]
    [InlineData("Possiamo lasciare le valigie prima del check-in?", GuestRequestTopics.Luggage)]
    [InlineData("Mi serve la fattura", GuestRequestTopics.Invoice)]
    public void Of_ARequestOfAGuest_FindsItsTopic(string text, string topic) => Assert.Contains(topic, GuestRequestTopics.Of(text));

    [Theory]
    [InlineData("Grazie, a presto!")]
    [InlineData("Abbiamo comprato lenzuola di cotone e un canestro")]
    [InlineData("")]
    [InlineData(null)]
    public void Of_AMessageThatAsksNothingKnown_IsEmpty(string? text) => Assert.Empty(GuestRequestTopics.Of(text));

    [Fact]
    public void Of_AStay_IsDividedByAFewCoarseThings()
    {
        var late = GuestStayContext.Of("22:30", 2, 1, "de-CH", new DateTime(2026, 7, 4, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal([GuestStayContext.Anyone, GuestStayContext.AfterNine, "group.family", "language.de", "season.summer"], late.Codes);

        var unknown = GuestStayContext.Of(null, 2, 0, "ja", new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal([GuestStayContext.Anyone, "group.couple", "language.other", "season.winter"], unknown.Codes);
        Assert.True(GuestStayContext.IsLate("late"));
        Assert.False(GuestStayContext.IsLate("20:59"));
    }
}
