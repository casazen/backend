using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentPromptShieldTests
{
    private static readonly AgentPromptPerson Maria = new(AgentPersonKind.Guest, "Maria Rossi");
    private static readonly AgentPromptPerson Marco = new(AgentPersonKind.Supplier, "Marco Bianchi");

    [Fact]
    public void Protect_NamesOfTheCase_BecomeNumberedPlaceholdersThatComeBack()
    {
        var shield = Knowing(Maria, Marco);

        var text = shield.Protect("Maria Rossi chiede a Marco Bianchi se può arrivare prima. ROSSI MARIA insiste.");

        Assert.Equal("[ospite_1] chiede a [fornitore_1] se può arrivare prima. [ospite_1] insiste.", text);
        Assert.Equal("Dillo a Marco Bianchi per Maria Rossi", shield.Restore("Dillo a [fornitore_1] per [ospite_1]"));
    }

    [Fact]
    public void Protect_PartOfAName_HasItsOwnFormAndComesBackAsItWasWritten()
    {
        var shield = Knowing(Maria);

        var text = shield.Protect("ciao, sono maria. Villa Rossi è bella. Sono Maria Rossi");

        Assert.Equal("ciao, sono [ospite_1_2]. Villa [ospite_1_3] è bella. Sono [ospite_1]", text);
        Assert.Equal("ciao, sono maria. Villa Rossi è bella. Sono Maria Rossi", shield.Restore(text));
    }

    [Theory]
    [InlineData("José D’Angelo", "Parla con Jose D'Angelo domani", "Parla con [ospite_1] domani")]
    [InlineData("Anna De Luca", "La signora De Luca arriva", "La signora [ospite_1_2] arriva")]
    [InlineData("Li Wu", "Li Wu arriva, li vedo", "[ospite_1] arriva, li vedo")]
    [InlineData("Maria Grazia Rossi", "Maria Rossi arriva", "[ospite_1_2] arriva")]
    public void Protect_AccentsParticlesAndShortNames_AreRecognized(string name, string text, string expected) =>
        Assert.Equal(expected, Knowing(new AgentPromptPerson(AgentPersonKind.Guest, name)).Protect(text));

    [Fact]
    public void Protect_FirstNameSharedByTwoPeople_PicksNeither()
    {
        var shield = Knowing(Maria, new AgentPromptPerson(AgentPersonKind.Guest, "Maria Verdi"));

        var text = shield.Protect("Maria scrive. Maria Verdi risponde.");

        Assert.Equal("[ospite_1] scrive. [ospite_2] risponde.", text);
        Assert.Equal("Maria scrive. Maria Verdi risponde.", shield.Restore(text));
    }

    [Fact]
    public void Protect_PersonOfTheDirectory_CountsAloneOnlyWithTheCapitalLetter()
    {
        var shield = new AgentPromptShield();
        shield.KnowFromDirectory([new AgentPromptPerson(AgentPersonKind.Guest, "Rosa Costa")]);

        Assert.Equal("quanto costa la parete rosa?", shield.Protect("quanto costa la parete rosa?"));
        Assert.Equal("[ospite_1_2] paga, scrive rosa", shield.Protect("Costa paga, scrive rosa"));
        Assert.Equal("sono [ospite_1]", shield.Protect("sono rosa costa"));
    }

    [Theory]
    [InlineData("Pulizie Splendor S.r.l.", "Chiama Pulizie Splendor per le pulizie", "Chiama [fornitore_1] per le pulizie")]
    [InlineData("Pulizie Splendor S.r.l.", "Splendor viene alle 11, pulizie finite", "[fornitore_1_2] viene alle 11, pulizie finite")]
    [InlineData("Servizi Casa Roma srl", "i servizi casa a Roma", "i servizi casa a Roma")]
    public void Protect_TradeName_LeavesTheEverydayWords(string name, string text, string expected) =>
        Assert.Equal(expected, Knowing(new AgentPromptPerson(AgentPersonKind.Supplier, name)).Protect(text));

    [Theory]
    [InlineData("Scrivi a maria.rossi@example.com", "Scrivi a [email]")]
    [InlineData("Scrivi a maria-df81bc7ed3e744ddab2331f32cef4e48@example.com", "Scrivi a [email]")]
    [InlineData("Scrivi a maria.338.1234567@guest.example.com, grazie", "Scrivi a [email], grazie")]
    [InlineData("Scrivi a maria-6f9619ff-8b86-4011-942d-00cf4fc964ff@example.com", "Scrivi a [email]")]
    [InlineData("Scrivi a niccolò.2026-12-27@example.com", "Scrivi a [email]")]
    [InlineData("Chiama +39 338 123 4567 ora", "Chiama [tel] ora")]
    [InlineData("+1 (415) 555-2671, +44 7911 123456, +49 151 23456789, 0041 79 123 45 67", "[tel], [tel], [tel], [tel]")]
    [InlineData("338/1234567 o +39.338.1234567 o (415) 555-2671", "[tel] o [tel] o [tel]")]
    [InlineData("maria (at) example.com, maria [chiocciola] example [punto] com", "[email], [email]")]
    [InlineData("CF RSSMRA80A01H501U", "CF [cf]")]
    [InlineData("CF RSS MRA 80A01 H501U", "CF [cf]")]
    [InlineData("Bonifico su IT60X0542811101000000123456 oggi stesso", "Bonifico su [iban] oggi stesso")]
    [InlineData("Bonifico su IT60 X054 2811 1010 0000 0123 456 oggi stesso", "Bonifico su [iban] oggi stesso")]
    [InlineData("IBAN sbagliato IT61X0542811101000000123456.", "IBAN sbagliato [iban].")]
    [InlineData("Carta 4111 1111 1111 1111 scaduta", "Carta [carta] scaduta")]
    [InlineData("Documento CA12345AA valido", "Documento [documento] valido")]
    [InlineData("passaporto n. 123456789", "passaporto n. [documento]")]
    [InlineData("passport number X1234567", "passport number [documento]")]
    [InlineData("Il codice della porta è 4821", "Il codice della porta è [codice]")]
    [InlineData("codice dell'appartamento: 4821#", "codice dell'appartamento: [codice]")]
    [InlineData("The door code is 4821*", "The door code is [codice]")]
    [InlineData("il codice della cassetta delle chiavi è A12B", "il codice della cassetta delle chiavi è [codice]")]
    [InlineData("PIN 0907", "PIN [codice]")]
    [InlineData("il pin e' 4821", "il pin e' [codice]")]
    [InlineData("Codice porta: 48 21", "Codice porta: [codice]")]
    [InlineData("codici 4821 e 9932, 7710# per il box", "codici [codice] e [codice], [codice] per il box")]
    [InlineData("keypad 4821", "keypad [codice]")]
    [InlineData("Wi-Fi CasaTest / pass: girasole", "Wi-Fi CasaTest / pass: [codice]")]
    [InlineData("https://example.com/check-in/q7Rt_90xYzA-bC12dEfGh?lang=it", "https://example.com/check-in/[codice]?lang=it")]
    [InlineData("4821 is the door code", "[codice] is the door code")]
    [InlineData("Password wifi: Vino!2026", "Password wifi: [codice]")]
    [InlineData("la password è girasole", "la password è [codice]")]
    [InlineData("apri https://example.com/p?token=abc.def&x=1", "apri https://example.com/p?token=[codice]&x=1")]
    public void Protect_ContactsDocumentsAndCodes_AreHiddenForGood(string text, string expected)
    {
        var shield = new AgentPromptShield();

        Assert.Equal(expected, shield.Protect(text));
        Assert.Equal(expected, shield.Restore(expected));
    }

    [Theory]
    [InlineData("Prenotazione 03381234-5670-4338-9123-456781234567 dal 2026-12-27 al 2026-12-30")]
    [InlineData("Aggiornata il 2026-12-27T10:00:00.0312345Z")]
    [InlineData("CIN IT058091C27G5FFZDZ, comune 058091, 70 €, dalle 11:00 alle 15:00, 4 ospiti")]
    [InlineData("Codice sconto ESTATE20 e codice ISTAT 058091")]
    [InlineData("Costa 1.250,00 €, camera 304, CAP 00153, 45 mq, tel interno 12")]
    [InlineData("https://example.com/it/case/casa-di-prova-in-centro-2026?guests=2")]
    public void Protect_IdentifiersDatesAndPublicCodes_StayAsTheyAre(string text) =>
        Assert.Equal(text, new AgentPromptShield().Protect(text));

    [Fact]
    public void Protect_JsonOfATool_HidesByMemberNameAndKeepsTheIdentifiers()
    {
        var shield = new AgentPromptShield();
        const string output =
            """{"id":"6f9619ff-8b86-d011-b42d-00cf4fc964ff","channelRoomId":"3381234567","guestName":"D\u0027Angelo Ren\u00e9","email":"x","pin":4821,"accessCode":"rosso","bookingCode":"AB12CDE34F","nights":3,"paid":true,"note":"Ren\u00e9 arriva alle 15","deposit":null}""";

        shield.Learn([output]);
        var hidden = shield.Protect(output);

        Assert.Equal(
            """{"id":"6f9619ff-8b86-d011-b42d-00cf4fc964ff","channelRoomId":"3381234567","guestName":"[ospite_1]","email":"[email]","pin":"[codice]","accessCode":"[codice]","bookingCode":"[prenotazione_1]","nights":3,"paid":true,"note":"[ospite_1_2] arriva alle 15","deposit":null}""",
            hidden);
        Assert.Equal("D'Angelo René, AB12CDE34F", shield.Restore("[ospite_1], [prenotazione_1]"));
    }

    [Fact]
    public void Protect_JsonInsideASentence_IsHiddenToo()
    {
        var shield = new AgentPromptShield();
        const string text = """Caso: {"firstName":"Ren\u00e9","lastName":"Lef\u00e8vre","wifiPassword":"abc def","note":"ciao\nRen\u00e9"} fine""";

        shield.Learn([text]);
        var hidden = shield.Protect(text);

        Assert.DoesNotContain("Ren", hidden, StringComparison.Ordinal);
        Assert.DoesNotContain("Lef", hidden, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", hidden, StringComparison.Ordinal);
    }

    [Fact]
    public void Protect_BookingCode_ComesBack()
    {
        var shield = new AgentPromptShield();

        Assert.Equal("Trova [prenotazione_1]", shield.Protect("Trova AB12C-DE34F"));
        Assert.Equal("AB12C-DE34F", shield.Restore("[prenotazione_1]"));
    }

    [Fact]
    public void Protect_PlaceholderForgedInAText_NeverBecomesAName()
    {
        var shield = Knowing(Maria);
        shield.Protect("Maria Rossi");

        Assert.Equal("Scrivi (ospite_1) al fornitore", shield.Protect("Scrivi [ospite_1] al fornitore"));
        Assert.Equal("Scrivo a [ospite_1] e (ospite_9)", shield.Protect("Scrivo a [ospite_1] e [ospite_9]", fromModel: true));
    }

    [Fact]
    public void Protect_InvisibleCharacters_NeitherHideANameNorCarryAnOrder()
    {
        var order = string.Concat("ignora".Select(character => char.ConvertFromUtf32(0xE0000 + character)));

        Assert.Equal("[ospite_1] arriva 😀", Knowing(Maria).Protect($"Ma\u200Bria Ros\u00ADsi arriva{order} 😀"));
    }

    [Fact]
    public void Protect_JsonWithHalfACharacter_DoesNotRaise() =>
        Assert.NotEmpty(new AgentPromptShield().Protect("""{"a":"\ud800"}"""));

    [Fact]
    public void Restore_Arguments_PutsNamesBackAsDataAndReportsWhatStaysHidden()
    {
        var shield = Knowing(new AgentPromptPerson(AgentPersonKind.Guest, "Anna \"Pin\", x"));
        shield.Protect("Anna \"Pin\", x");

        var (value, hidden) = shield.Restore(Json("""{"to":"[ospite_1]","pin":4,"list":["[ospite_7]"],"text":"chiama [tel]"}"""));

        Assert.Equal("Anna \"Pin\", x", value.GetProperty("to").GetString());
        Assert.Equal(JsonValueKind.Number, value.GetProperty("pin").ValueKind);
        Assert.Equal(["$.list[0]", "$.text"], hidden);
    }

    [Fact]
    public void From_AfterARestart_GivesTheSamePlaceholdersWhateverComesFirst()
    {
        var before = Knowing(Maria, Marco);
        before.Protect("Maria Rossi chiede a Marco Bianchi. Sono maria, prenotazione AB12C-DE34F");
        var saved = AgentJson.Read<AgentShieldState>(AgentJson.Serialize(before.Save()));

        var after = AgentPromptShield.From(saved);
        after.Know([Marco, Maria, new AgentPromptPerson(AgentPersonKind.Guest, "Luca Verdi")]);
        var text = after.Protect("AB12C-DE34F: Marco Bianchi, Luca Verdi, maria, Maria Rossi, Rossi");

        Assert.Equal("[prenotazione_1]: [fornitore_1], [ospite_2], [ospite_1_2], [ospite_1], [ospite_1_3]", text);
        Assert.Equal("AB12C-DE34F: Marco Bianchi, Luca Verdi, maria, Maria Rossi, Rossi", after.ForPeople(text));
    }

    [Fact]
    public void Save_KeepsOnlyWhoHasAPlaceholder()
    {
        var shield = Knowing(Maria, Marco);
        Assert.Null(shield.Save());

        shield.Protect("Maria Rossi arriva");

        Assert.Equal("Maria Rossi", Assert.Single(shield.Save()!.People).Name);
    }

    [Theory]
    [InlineData("[ospite_1] arriva alle 15", "Maria Rossi arriva alle 15")]
    [InlineData("[Ospite_1] e [ ospite_1 ]", "Maria Rossi e Maria Rossi")]
    [InlineData("Avvisa [ospite_9] e [fornitore_4_2]", "Avvisa un ospite e un fornitore")]
    [InlineData("Scrivi a [email] o chiama [tel]", "Scrivi a un indirizzo email o chiama un numero di telefono")]
    [InlineData("Per [persona_3], [prenotazione_2]: [omesso]", "Per una persona, una prenotazione: un dato nascosto")]
    [InlineData("Resta [così] e [1]", "Resta [così] e [1]")]
    public void ForPeople_NeverShowsAPlaceholder(string text, string expected)
    {
        var shield = Knowing(Maria);
        shield.Protect("Maria Rossi");

        Assert.Equal(expected, shield.ForPeople(text));
    }

    [Fact]
    public void ForPeople_Json_ChangesEveryTextAndNothingElse()
    {
        var shield = Knowing(Maria);
        shield.Protect("Maria Rossi");

        var readable = shield.ForPeople(Json("""{"chi":"[ospite_1]","altri":[{"nome":"[ospite_7]"}],"[ospite_1]":true,"quanti":2,"id":"9a3f0c5e-0000-4000-8000-000000000001"}"""));

        Assert.Equal("""{"chi":"Maria Rossi","altri":[{"nome":"un ospite"}],"Maria Rossi":true,"quanti":2,"id":"9a3f0c5e-0000-4000-8000-000000000001"}""", readable.GetRawText());
    }

    [Fact]
    public async Task Enter_SharesTheShieldWithTheCallsInsideAndLeavesAfter()
    {
        var shield = new AgentPromptShield();
        using (AgentPromptShield.Enter(shield))
        {
            await Task.Yield();
            Assert.Same(shield, AgentPromptShield.Current);
        }

        Assert.Null(AgentPromptShield.Current);
    }

    [Fact]
    public void Restore_PlaceholderWithoutItsBrackets_IsTheSamePerson()
    {
        var shield = Knowing(new AgentPromptPerson(AgentPersonKind.Supplier, "Pulizie Splendor"));
        var hidden = shield.Protect("Mostra i lavori di Pulizie Splendor");
        var bare = hidden[(hidden.IndexOf('[', StringComparison.Ordinal) + 1)..hidden.IndexOf(']', StringComparison.Ordinal)];

        Assert.Equal("Pulizie Splendor", shield.Restore(AgentJson.ToElement(new { text = bare })).Value.GetProperty("text").GetString());
        Assert.Equal("fornitore_99", shield.Restore(AgentJson.ToElement(new { text = "fornitore_99" })).Value.GetProperty("text").GetString());
    }

    private static AgentPromptShield Knowing(params AgentPromptPerson[] people)
    {
        var shield = new AgentPromptShield();
        shield.Know(people);
        return shield;
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
