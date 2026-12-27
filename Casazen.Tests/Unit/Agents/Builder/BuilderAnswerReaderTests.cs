using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

/// <summary>An answer is read by the code only when all of it is understood: whatever is left over is for the AI.</summary>
public class BuilderAnswerReaderTests
{
    private static readonly DateOnly Today = new(2026, 12, 20);

    private static readonly AgentRequestName Navigli = House("11111111-1111-1111-1111-111111111111", "Casa Navigli");
    private static readonly AgentRequestName Trastevere = House("22222222-2222-2222-2222-222222222222", "Casa Trastevere");
    private static readonly AgentRequestName Vista = House("33333333-3333-3333-3333-333333333333", "Navigli Vista");

    [Theory]
    [InlineData("2027-01-10", "2027-01-10", null)]
    [InlineData("10/01/2027", "2027-01-10", null)]
    [InlineData("10/1", "2027-01-10", null)]
    [InlineData("il 10 gennaio", "2027-01-10", null)]
    [InlineData("Arriva il 10 gennaio 2028", "2028-01-10", null)]
    [InlineData("January 10th", "2027-01-10", null)]
    [InlineData("10 Jan", "2027-01-10", null)]
    [InlineData("1° gennaio", "2027-01-01", null)]
    [InlineData("il primo gennaio", "2027-01-01", null)]
    [InlineData("oggi", "2026-12-20", null)]
    [InlineData("dopodomani", "2026-12-22", null)]
    [InlineData("tomorrow please", "2026-12-21", null)]
    [InlineData("domenica 10 gennaio", "2027-01-10", null)]
    [InlineData("il 5", "2027-01-05", null)]
    [InlineData("dal 10 al 12 gennaio", "2027-01-10", "2027-01-12")]
    [InlineData("10-12 gennaio", "2027-01-10", "2027-01-12")]
    [InlineData("dal 30 al 2 gennaio", "2026-12-30", "2027-01-02")]
    [InlineData("from January 10 to 12", "2027-01-10", "2027-01-12")]
    [InlineData("dal 28 dicembre al 3 gennaio", "2026-12-28", "2027-01-03")]
    [InlineData("dal 10/01 al 12/01", "2027-01-10", "2027-01-12")]
    public void Arrival_IsReadWithTheDepartureWhenItIsThere(string answer, string from, string? to) =>
        Reads(Need(AgentToolNeedKind.Day, "checkIn", "checkOut"), answer, to is null ? new { checkIn = from } : new { checkIn = from, checkOut = to });

    [Theory]
    [InlineData("31/02/2027")]
    [InlineData("il 31 aprile")]
    [InlineData("2027-13-01")]
    public void Day_ThatDoesNotExist_IsAskedAgain(string answer) => Refuses(Need(AgentToolNeedKind.Day, "checkIn", "checkOut"), answer, "DataInvalidDate");

    [Theory]
    [InlineData("anzi, annulla")]
    [InlineData("non lo so ancora")]
    [InlineData("il weekend dopo l'Epifania")]
    [InlineData("venerdì 10 gennaio")]
    [InlineData("il 10 gennaio alle 15")]
    [InlineData("il 10 gennaio, ma in un'altra casa")]
    [InlineData("dopo il 10 gennaio")]
    [InlineData("forse il 10 gennaio")]
    [InlineData("verso metà mese")]
    public void Day_WithSomethingElse_IsForTheAi(string answer) => IsForTheAi(Need(AgentToolNeedKind.Day, "checkIn", "checkOut"), answer);

    [Theory]
    [InlineData("due", "nights", 2)]
    [InlineData("2 notti", "nights", 2)]
    [InlineData("resta una notte", "nights", 1)]
    [InlineData("for three nights", "nights", 3)]
    [InlineData("una settimana", "nights", 7)]
    [InlineData("due settimane", "nights", 14)]
    [InlineData("12 notti", "nights", 12)]
    [InlineData("il 12", "checkOut", "2027-01-12")]
    [InlineData("fino al 12", "checkOut", "2027-01-12")]
    [InlineData("12 gennaio", "checkOut", "2027-01-12")]
    [InlineData("dal 10 al 12 gennaio", "checkOut", "2027-01-12")]
    [InlineData("riparte il 3", "checkOut", "2027-02-03")]
    public void Departure_IsADayOrTheNights(string answer, string argument, object value) =>
        Reads(Need(AgentToolNeedKind.DayOrNumber, "checkOut", "nights") with { After = new DateOnly(2027, 1, 10) }, answer, new Dictionary<string, object> { [argument] = value });

    [Theory]
    [InlineData("12")]
    [InlineData("3 giorni")]
    [InlineData("dal 9 al 12 gennaio")]
    [InlineData("almeno 2 notti")]
    [InlineData("due notti, anzi tre")]
    public void Departure_ThatCanMeanTwoThings_IsForTheAi(string answer) => IsForTheAi(Need(AgentToolNeedKind.DayOrNumber, "checkOut", "nights") with { After = new DateOnly(2027, 1, 10) }, answer);

    [Theory]
    [InlineData("in due", 2, null, null)]
    [InlineData("2", 2, null, null)]
    [InlineData("sono 4 persone", 4, null, null)]
    [InlineData("una coppia", 2, null, null)]
    [InlineData("una coppia con un bambino", 2, 1, null)]
    [InlineData("2 adulti e 2 bambini", 2, 2, null)]
    [InlineData("due adulti e due bambini di 5 e 8 anni", 2, 2, new[] { 5, 8 })]
    [InlineData("4 persone, 3 adulti e 1 bambino", 3, 1, null)]
    [InlineData("2 adults, no children", 2, 0, null)]
    [InlineData("two adults and one child aged 5", 2, 1, new[] { 5 })]
    public void Guests_AreAdultsChildrenAndTheirAges(string answer, int adults, int? children, int[]? ages)
    {
        var expected = new Dictionary<string, object> { ["adults"] = adults };
        if (children is not null)
            expected["children"] = children;
        if (ages is not null)
            expected["childrenAges"] = ages;
        Reads(Need(AgentToolNeedKind.People, "adults", "children", "childrenAges"), answer, expected);
    }

    [Theory]
    [InlineData("un bambino")]
    [InlineData("2 adulti e 2 bambini di 5 anni")]
    [InlineData("3 persone e un bambino")]
    [InlineData("2 adulti e un cane")]
    [InlineData("due o tre")]
    [InlineData("nessuno")]
    public void Guests_NotClear_AreForTheAi(string answer) => IsForTheAi(Need(AgentToolNeedKind.People, "adults", "children", "childrenAges"), answer);

    [Theory]
    [InlineData("5 e 8", new[] { 5, 8 })]
    [InlineData("cinque, otto", new[] { 5, 8 })]
    [InlineData("hanno 5 e 8 anni", new[] { 5, 8 })]
    [InlineData("uno 5 e uno 8", new[] { 5, 8 })]
    public void Ages_AreReadInOrder(string answer, int[] ages) => Reads(Need(AgentToolNeedKind.Numbers, "childrenAges"), answer, new { childrenAges = ages });

    [Theory]
    [InlineData("240", 240)]
    [InlineData("240 euro", 240)]
    [InlineData("€ 240,50", 240.5)]
    [InlineData("240.5", 240.5)]
    [InlineData("1.200 €", 1200)]
    [InlineData("1.200,50", 1200.5)]
    [InlineData("1,200.50", 1200.5)]
    [InlineData("no, 200 euro", 200)]
    [InlineData("facciamo 200", 200)]
    public void Amount_IsReadAsPeopleWriteIt(string answer, decimal amount) => Reads(Price(), answer, new { total = amount });

    [Theory]
    [InlineData("sì")]
    [InlineData("va bene")]
    [InlineData("ok, perfetto")]
    [InlineData("yes, that is fine")]
    [InlineData("Va bene 250 €")]
    [InlineData("choice_1")]
    public void Yes_ToTheOnlyChoice_IsThatChoice(string answer) => Reads(Price(), answer, new { priceKind = "calculated", total = 250 });

    [Theory]
    [InlineData("120 a notte")]
    [InlineData("240 franchi")]
    [InlineData("il 10% in meno")]
    [InlineData("240 + 30")]
    [InlineData("circa 240")]
    [InlineData("va bene ma senza la tassa")]
    [InlineData("99999999999999999999999999999999999")]
    public void Amount_ThatIsNotTheTotal_IsForTheAi(string answer) => IsForTheAi(Price(), answer);

    [Theory]
    [InlineData("Va bene il prezzo calcolato")]
    [InlineData("ok, il totale proposto va bene")]
    [InlineData("the calculated price is fine")]
    public void Amount_AcceptedInWords_IsTheOneThatWasOffered(string answer) => Reads(Price(), answer, new { priceKind = "calculated", total = 250 });

    [Fact]
    public void Amount_RefusedOrBelowZero_IsAskedAgain()
    {
        Refuses(Price(), "no", "DataOtherAmount");
        Refuses(Price(), "-5", "DataInvalidAmount");
    }

    [Theory]
    [InlineData("ha telefonato", "direct")]
    [InlineData("mi ha scritto su whatsapp", "direct")]
    [InlineData("Prenotazione diretta", "direct")]
    [InlineData("choice_1", "direct")]
    [InlineData("da Booking", "bookingCom")]
    [InlineData("booking.com", "bookingCom")]
    public void Choice_IsFoundByItsWords(string answer, string channel) => Reads(Channel(), answer, new { channel });

    [Theory]
    [InlineData("da Airbnb o da Booking")]
    [InlineData("non è diretta")]
    [InlineData("me l'ha mandato mia sorella")]
    [InlineData("diretta, e si chiama Luca Bianchi")]
    public void Choice_NotClear_IsForTheAi(string answer) => IsForTheAi(Channel(), answer);

    [Theory]
    [InlineData("Luca Bianchi", "Luca Bianchi")]
    [InlineData("luca bianchi", "Luca Bianchi")]
    [InlineData("Luca La Rocca", "Luca La Rocca")]
    [InlineData("Si chiama Anna De Rossi.", "Anna De Rossi")]
    [InlineData("a nome di Jean-Luc O'Neil", "Jean-Luc O'Neil")]
    public void Name_IsReadWithoutWhatIsAroundIt(string answer, string name) => Reads(Need(AgentToolNeedKind.PersonName, "guestFirstName", "guestId"), answer, new { guestFirstName = name });

    [Theory]
    [InlineData("Annulla")]
    [InlineData("Luca")]
    [InlineData("lascia perdere")]
    [InlineData("Non lo so")]
    [InlineData("Casa Navigli")]
    [InlineData("Luca Bianchi, luca@example.com")]
    [InlineData("il cliente di ieri")]
    public void Name_ThatCanBeSomethingElse_IsForTheAi(string answer) => IsForTheAi(Need(AgentToolNeedKind.PersonName, "guestFirstName", "guestId"), answer);

    [Fact]
    public void Email_IsReadWithThePhoneNumber()
    {
        var need = Need(AgentToolNeedKind.Email, "guestEmail", "guestPhone");

        Reads(need, "luca.bianchi@example.com", new { guestEmail = "luca.bianchi@example.com" });
        Reads(need, "La sua email è luca.bianchi@example.com, telefono 333 1234567", new { guestEmail = "luca.bianchi@example.com", guestPhone = "333 1234567" });
        Refuses(need, "luca.bianchi@", "DataInvalidEmail");
        IsForTheAi(need, "non ce l'ha");
        IsForTheAi(need, "luca@example.com, ma cambia la casa");
        IsForTheAi(need, "luca@example.com o anna@example.com");
    }

    [Fact]
    public void House_IsOneOfThoseThePersonCanSee()
    {
        var need = Need(AgentToolNeedKind.House, "propertyId");

        Reads(need, Trastevere.Id!, new { propertyId = Trastevere.Id });
        Reads(need, "a Trastevere", new { propertyId = Trastevere.Id });
        Refuses(need, "44444444-4444-4444-4444-444444444444", "DataUnknownHouse");
        IsForTheAi(need, "quella al mare");
        IsForTheAi(need, "Trastevere, per 2 notti");

        var both = BuilderAnswerReader.Read(need, "navigli", Today, [Navigli, Trastevere, Vista]);
        Assert.Equal([Navigli.Id, Vista.Id], both.Among.Select(house => house.Id));
    }

    [Theory]
    [InlineData(AgentToolNeedKind.Text, "tre lenzuola")]
    [InlineData(AgentToolNeedKind.Number, "due o tre")]
    [InlineData(AgentToolNeedKind.Number, "2,5")]
    [InlineData(AgentToolNeedKind.Day, "")]
    public void Words_WithNoRule_AreForTheAi(AgentToolNeedKind kind, string answer) => IsForTheAi(Need(kind, "value"), answer);

    [Fact]
    public void Answer_ThatAlsoRepeatsWhatWasSaid_IsReadForWhatWasAsked()
    {
        string[] said = ["Add a booking for Ginevra Quaranta", "Casa Navigli", "From 12 to 15 April", "Ginevra Quaranta, 2 adults"];

        Reads(Need(AgentToolNeedKind.People, "adults", "children", "childrenAges"), "Ginevra Quaranta, 2 adults", new { adults = 2 }, said[..3]);
        Reads(Channel(), "Direct booking, 2 adults", new { channel = "direct" }, said);
        Reads(Need(AgentToolNeedKind.House, "propertyId"), "Casa Trastevere; Ginevra Quaranta", new { propertyId = Trastevere.Id }, said);
    }

    [Theory]
    [InlineData("Ginevra Quaranta, 240,50 euro", 240.5)]
    [InlineData("Casa Navigli; 1,200.50", 1200.5)]
    [InlineData("Ginevra Quaranta,240 euro", 240)]
    public void Answer_ThatRepeatsWhatWasSaidBeforeAnAmount_KeepsTheCommaOfTheAmount(string answer, decimal amount) =>
        Reads(Need(AgentToolNeedKind.Amount, "total") with { Currency = "EUR" }, answer, new { total = amount }, ["Add a booking for Ginevra Quaranta", "Casa Navigli"]);

    [Theory]
    [InlineData("Direct booking, 3 adults")]
    [InlineData("Direct booking, but she pays less")]
    [InlineData("Airbnb, Direct booking")]
    [InlineData("Ginevra Quaranta, 2 adults")]
    public void Answer_WithAPartThatSaysSomethingElse_IsForTheAi(string answer) =>
        Assert.Equal(BuilderReading.ForTheAi, BuilderAnswerReader.Read(Channel(), answer, Today, [Navigli, Trastevere], ["Add a booking for Ginevra Quaranta", "Ginevra Quaranta, 2 adults"]));

    [Fact]
    public void Choice_SaidAsItsLabelInTheOtherLanguage_IsThatOne()
    {
        Reads(Channel(), "Direct booking", new { channel = "direct" });
        Reads(Channel(), "prenotazione diretta", new { channel = "direct" });
        Reads(Channel(), "booking", new { channel = "bookingCom" });
    }

    private static AgentToolNeed Need(AgentToolNeedKind kind, string argument, params string[] others) => new(kind, argument, "E poi?") { OtherArguments = others };

    private static AgentToolNeed Price() => Need(AgentToolNeedKind.Amount, "total") with { Currency = "EUR", Choices = [new AgentToolNeedChoice("Va bene 250 €", AgentJson.ToElement(new { priceKind = "calculated", total = 250 }))] };

    private static AgentToolNeed Channel() => Need(AgentToolNeedKind.Choice, "channel") with
    {
        Choices =
        [
            new AgentToolNeedChoice("Prenotazione diretta", AgentJson.ToElement(new { channel = "direct" }))
            {
                Words = AgentStayTexts.Get("StayChannelDirectWords", "it").Split(' '),
                Labels = [AgentStayTexts.Get("StayChannelDirect", "it"), AgentStayTexts.Get("StayChannelDirect", "en")],
            },
            new AgentToolNeedChoice("Airbnb", AgentJson.ToElement(new { channel = "airbnb" })) { Words = ["airbnb"] },
            new AgentToolNeedChoice("Booking.com", AgentJson.ToElement(new { channel = "bookingCom" })) { Words = ["booking", "com"] },
        ],
    };

    private static AgentRequestName House(string id, string label) => new(AgentRequestNameKind.House, string.Empty, id, label);

    private static BuilderReading Read(AgentToolNeed need, string answer) => BuilderAnswerReader.Read(need, answer, Today, [Navigli, Trastevere]);

    private static void Reads(AgentToolNeed need, string answer, object expected, IReadOnlyList<string>? said = null)
    {
        var reading = BuilderAnswerReader.Read(need, answer, Today, [Navigli, Trastevere], said);
        Assert.True(reading.Values is not null, $"«{answer}» was not read: {reading.Problem}");
        Assert.True(JsonElement.DeepEquals(AgentJson.ToElement(expected), reading.Values.Value), reading.Values.Value.GetRawText());
    }

    private static void Refuses(AgentToolNeed need, string answer, string problem) => Assert.Equal((null, AgentBuilderTexts.Of(problem)), (Read(need, answer).Values?.GetRawText(), Read(need, answer).Problem));

    private static void IsForTheAi(AgentToolNeed need, string answer)
    {
        var reading = Read(need, answer);
        Assert.True(reading is { Values: null, Problem: null }, $"«{answer}» was read as {reading.Values?.GetRawText() ?? reading.Problem}");
    }
}
