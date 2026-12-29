using System.Net;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Agents.Builder;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>What a function needs is asked, read and put in its place by the code: the AI is called to understand the job, and again only for an answer no rule can read.</summary>
public class BuilderFormPostgresTests(AgentBuilderFactory factory, ITestOutputHelper output) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderFactory>
{
    private const string Text = "Crea una prenotazione per Luca La Rocca";
    private const string Email = "luca.larocca@example.com";
    private const string Phone = "333 1234567";
    private const string FormOpen = "CasaZen is asking the person for the values";

    private static readonly JsonElement Understands = Understood("action", "Creare una prenotazione per guest_1", names: [("guest", "Luca La Rocca")], functions: [BookingsCreateTool.Name], once: true);

    private static readonly Call Creates = new(BookingsCreateTool.Name, new { guestFirstName = "Luca", guestLastName = "La Rocca" });

    private DateOnly From => DateOnly.FromDateTime(Now).AddDays(20);

    [PostgresFact]
    public async Task Booking_FromTheNameAlone_AsksSevenThingsWithoutTheAi_AndStaysUnderItsCeiling()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates);

        var request = await StartAsync(client, Text);
        List<(string Kind, string Text)> asked = [];
        foreach (var answer in new[] { world.Navigli.Id.ToString(), $"{From:yyyy-MM-dd}", "due notti", "in due", "ha telefonato", "va bene", $"{Email}, {Phone}" })
        {
            var question = request.GetProperty("question");
            asked.Add((question.GetProperty("kind").GetString()!, question.GetProperty("text").GetString()!));
            request = await AnswerAsync(client, request, answer);
        }

        Assert.Equal(["property", "date", "date", "text", "choice", "choice", "text"], asked.Select(question => question.Kind));
        Assert.Equal(
            ["In quale casa?", "Quando arriva l’ospite?", "Quando parte?", "Quante persone sono?", "Da dove arriva la prenotazione?", "Dal ", "Qual è l’email dell’ospite?"],
            asked.Select((question, index) => question.Text[..(index == 5 ? 4 : question.Text.IndexOf('?', StringComparison.Ordinal) + 1)]));
        Assert.StartsWith("Creo la prenotazione di Luca La Rocca dal ", request.GetProperty("question").GetProperty("text").GetString());
        Assert.Empty(await StaysAsync(world.Navigli));

        var done = await AnswerAsync(client, request, "yes");

        Assert.Equal(("done", 0, 2), (StatusOf(done), script.Remaining, script.Requests.Count));
        Assert.Contains("/app/short-rent/bookings/", done.GetProperty("result").GetProperty("url").GetString());
        var stay = Assert.Single(await StaysAsync(world.Navigli));
        Assert.Equal((From, From.AddDays(2), 2), (DateOnly.FromDateTime(stay.CheckInDate), DateOnly.FromDateTime(stay.CheckOutDate), stay.NumberOfGuests));
        Assert.Equal((Email, Phone, "Luca", "La Rocca"), (stay.Guest.Email, stay.Guest.PhoneNumber, stay.Guest.FirstName, stay.Guest.LastName));

        var bill = await BuilderBill.InputAsync(script.Requests);
        output.WriteLine($"booking: {bill} in {script.Requests.Count} calls");
        Assert.True(bill < BuilderBill.MostForABooking, $"booking: {bill}");
    }

    [PostgresFact]
    public async Task FreeAnswer_IsOneMoreCall_AndTheOthersAreStillReadByTheCode()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates, new Call(BookingsCreateTool.Name, new { propertyId = world.Navigli.Id, checkIn = From, nights = 2, guestFirstName = "Luca", guestLastName = "La Rocca" }));

        var request = await AnswerAllAsync(client, await StartAsync(client, Text), world.Navigli.Id.ToString(), "il weekend dopo il ponte, due notti", "in due", "diretta", "va bene", Email);

        Assert.Equal(("asking", 0, 3), (StatusOf(request), script.Remaining, script.Requests.Count));
        Assert.Contains(FormOpen, script.Requests[2].System);
        Assert.Contains("il weekend dopo il ponte", AgentJson.Serialize(script.Requests[2].Messages).Replace("\\u0022", "\"", StringComparison.Ordinal));
        Assert.Contains("Quando arriva", script.Requests[2].Messages[0].Content);
        Assert.Equal(("done", 3), (StatusOf(await AnswerAsync(client, request, "yes")), script.Requests.Count));
        Assert.Single(await StaysAsync(world.Navigli));

        var more = await BuilderBill.InputAsync(script.Requests[2]);
        output.WriteLine($"free answer: {more}, whole booking: {await BuilderBill.InputAsync(script.Requests)}");
        Assert.True(more < BuilderBill.MostToAct, $"free answer: {more}");
    }

    [PostgresFact]
    public async Task Answer_ThatIsNotValid_BringsTheSameQuestionBackWithTheReason()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates);
        var arrival = await AnswerAllAsync(client, await StartAsync(client, Text), world.Navigli.Id.ToString());

        var wrong = await AnswerAsync(client, arrival, "31/02/2027");
        var past = await AnswerAsync(client, wrong, "01/01/2020");

        Assert.Equal("Questa data non esiste. Quando arriva l’ospite?", QuestionTextOf(wrong));
        Assert.NotEqual(QuestionOf(arrival), QuestionOf(wrong));
        Assert.Equal("Quando parte? Scrivi il giorno oppure quante notti resta.", QuestionTextOf(past));
        await ProblemAsync(await PostAnswerAsync(client, arrival, $"{From:yyyy-MM-dd}"), HttpStatusCode.Conflict, "agent_request_question_changed");

        var refused = await AnswerAllAsync(client, past, "2 notti", "in due");
        Assert.StartsWith("L’arrivo deve essere da oggi in poi", QuestionTextOf(refused));
        Assert.StartsWith("Da dove arriva la prenotazione?", QuestionTextOf(await AnswerAsync(client, refused, $"{From:dd/MM/yyyy}")));
        Assert.Equal((0, 2), (script.Remaining, script.Requests.Count));
    }

    [PostgresFact]
    public async Task PriceOrEmail_ThatIsNotValid_IsAskedAgainToo()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates);
        var price = await AnswerAllAsync(client, await StartAsync(client, Text), "Navigli", $"dal {From:dd/MM/yyyy} al {From.AddDays(2):dd/MM/yyyy}", "in due", "diretta");

        var no = await AnswerAsync(client, price, "no");
        var email = await AnswerAsync(client, no, "200");
        var wrong = await AnswerAsync(client, email, "luca.larocca@");

        Assert.StartsWith("Va bene: scrivi l'importo giusto. Dal ", QuestionTextOf(no));
        Assert.StartsWith("Qual è l’email", QuestionTextOf(email));
        Assert.StartsWith("Questa email non è scritta bene.", QuestionTextOf(wrong));
        Assert.Contains("200", QuestionTextOf(await AnswerAsync(client, wrong, Email)));
        Assert.Equal((0, 2), (script.Remaining, script.Requests.Count));
    }

    [PostgresFact]
    public async Task File_SentToAQuestion_IsReadFromWhereTheJobIs()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(
            Understands, Creates, Json(new { about = "Una richiesta di soggiorno", values = new[] { new { name = "notti", value = "2" } } }),
            new Call(BookingsCreateTool.Name, new { propertyId = world.Navigli.Id, checkIn = From, nights = 2, adults = 2 }));
        var arrival = await AnswerAsync(client, await StartAsync(client, Text), world.Navigli.Id.ToString());

        var channel = await SendAsync(client, arrival, "richiesta.csv", "text/csv", "arrivo;notti;ospiti\n10/01;2;2");

        Assert.Equal("Da dove arriva la prenotazione?", QuestionTextOf(Shown(await ReadAsync(channel))));
        Assert.Equal((0, 4), (script.Remaining, script.Requests.Count));
        Assert.Contains(FormOpen, script.Requests[3].System);
        Assert.Contains("Una richiesta di soggiorno", script.Requests[3].Messages[0].Content);
    }

    [PostgresFact]
    public async Task Contacts_GivenToAQuestion_NeverReachTheAi_AndAreStillUsed()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var inThree = new { propertyId = world.Navigli.Id, checkIn = From, nights = 2, adults = 3, channel = "direct", priceKind = "agreed", total = 300, guestFirstName = "Luca", guestLastName = "La Rocca" };
        var script = Thinks(Understands, Creates, new Call(BookingsCreateTool.Name, inThree));
        var confirm = await AnswerAllAsync(client, await StartAsync(client, Text), world.Navigli.Id.ToString(), $"{From:yyyy-MM-dd}", "2", "in due", "diretta", "va bene", $"{Email} tel {Phone}");

        var changed = await AnswerAsync(client, confirm, "anzi sono in tre e facciamo 300 euro");

        Assert.StartsWith("Creo la prenotazione di Luca La Rocca dal ", QuestionTextOf(changed));
        Assert.Contains("300", QuestionTextOf(changed));
        Assert.Equal("done", StatusOf(await AnswerAsync(client, changed, "yes")));
        var stay = Assert.Single(await StaysAsync(world.Navigli));
        Assert.Equal((Email, Phone, 3, 300m), (stay.Guest.Email, stay.Guest.PhoneNumber, stay.NumberOfGuests, stay.TotalPrice));
        Assert.Equal(3, script.Requests.Count);
        Assert.All(Factory.Mind.Sent, sent => Assert.DoesNotMatch("(?i)larocca|example\\.com|1234567", sent));
        Assert.All(script.Requests, request => Assert.DoesNotMatch("email_1|phone_1|\\[email\\]|\\[tel\\]", AgentJson.Serialize(request.Messages)));
    }

    [PostgresFact]
    public async Task ChangeOfMind_WhileAContactIsAsked_IsReadByTheAiFromWhereTheJobIs()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var stay = new { propertyId = world.Trastevere.Id, checkIn = From, nights = 2, adults = 2, channel = "direct", priceKind = "agreed", total = 200, guestFirstName = "Luca", guestLastName = "La Rocca" };
        var script = Thinks(Understands, Creates, new Call(BookingsCreateTool.Name, stay), Done("Ho creato la prenotazione."));
        var email = await AnswerAllAsync(client, await StartAsync(client, Text), world.Navigli.Id.ToString(), $"{From:yyyy-MM-dd}", "2", "in due", "diretta", "200 euro");

        var otherHouse = await AnswerAsync(client, email, "aspetta, mettilo a Trastevere");
        var stopped = await AnswerAsync(client, otherHouse, "anzi, annulla");

        Assert.StartsWith("Qual è l’email", QuestionTextOf(otherHouse));
        Assert.Contains("house_", script.Requests[2].Messages[0].Content);
        Assert.Equal(("done", "action", 0), (StatusOf(stopped), stopped.GetProperty("result").GetProperty("kind").GetString(), script.Remaining));
        Assert.Contains(AgentBuilderTexts.Of("ActionNotDone"), SaidBy(stopped, "casazen"));
        Assert.DoesNotContain("Ho creato la prenotazione.", SaidBy(stopped, "casazen"));
        Assert.All(script.Requests.Skip(2), sent => Assert.Contains(FormOpen, sent.System));
        Assert.Empty(await StaysAsync(world.Navigli));
        Assert.DoesNotContain(await StaysAsync(world.Trastevere), made => made.Id != world.Booking.Id);
    }

    [PostgresFact]
    public async Task AnotherJob_IsUnderstoodFromTheStart()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates, SomethingElse(), Understood("page", "Vedere le prenotazioni", "Ecco le prenotazioni.", page: Page("bookings")));

        var page = await AnswerAsync(client, await StartAsync(client, Text), "lascia stare, fammi vedere le prenotazioni di questa settimana");

        Assert.Equal(("done", "navigation", 0), (StatusOf(page), page.GetProperty("result").GetProperty("kind").GetString(), script.Remaining));
        Assert.Null(AgentRequestState.FromStored((await StoredAsync(IdOf(page))).StateJson).Form);
        Assert.DoesNotContain(FormOpen, script.Requests[3].System);
    }

    [PostgresFact]
    public async Task Questions_OfAFunction_HaveAnEnd()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates);
        var request = await StartAsync(client, Text);

        for (var question = 1; question <= 10; question++)
        {
            Assert.Equal("asking", StatusOf(request));
            request = await AnswerAsync(client, request, Guid.NewGuid().ToString());
        }

        Assert.Equal(("notPossible", 2), (StatusOf(request), script.Requests.Count));
        Assert.Equal("Mi mancano ancora dei dati", request.GetProperty("gap").GetProperty("title").GetString());
    }

    [PostgresFact]
    public async Task House_OfAnotherOrganization_IsNotOneOfThem()
    {
        var world = await WorldAsync();
        var other = await SeedAsync("Casa degli altri (TEST)");
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates);

        var again = await AnswerAsync(client, await StartAsync(client, Text), other.House.Id.ToString());

        Assert.Equal("Non trovo questa casa. In quale casa?", QuestionTextOf(again));
        Assert.Equal(["Casa Navigli (TEST)", "Casa Trastevere (TEST)"], OptionsOf(again).Order());
        Assert.Equal(2, script.Requests.Count);
    }

    [PostgresFact]
    public async Task Nights_AlreadyTaken_AreSaidAtOnce_WithWhatCanTakeTheirPlace()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(Understands, Creates);

        var taken = await AnswerAllAsync(client, await StartAsync(client, Text), world.Trastevere.Id.ToString(), $"{world.Booking.CheckInDate:yyyy-MM-dd}", "2", "in due");

        Assert.StartsWith("In quelle date Casa Trastevere (TEST) non è libera.", QuestionTextOf(taken));
        Assert.Contains("Casa Navigli (TEST)", OptionsOf(taken));
        var email = await AnswerAllAsync(client, taken, KeyOf(taken, "Casa Navigli (TEST)"), "diretta", "va bene");
        Assert.StartsWith("Qual è l’email", QuestionTextOf(email));
        await AnswerAllAsync(client, email, Email, "yes");
        Assert.Equal(DateOnly.FromDateTime(world.Booking.CheckInDate), DateOnly.FromDateTime(Assert.Single(await StaysAsync(world.Navigli)).CheckInDate));
        Assert.Equal(2, script.Requests.Count);
    }

    [PostgresFact]
    public async Task Price_OfAStay_IsAskedByTheCodeAndToldByTheAi()
    {
        var world = await WorldAsync();
        var script = Thinks(
            Understood("action", "Sapere quanto costano due notti", functions: [BookingsQuoteTool.Name], question: Ask("In quale casa?", "house")),
            new Call(BookingsQuoteTool.Name, new { nights = 2 }), Done("Costa 200 euro."));
        var client = Client(world.OwnerId);

        var told = await AnswerAllAsync(client, await StartAsync(client, "quanto costano due notti?"), world.Navigli.Id.ToString(), $"{From:yyyy-MM-dd}", "in due");

        Assert.Equal(("done", 0, 3), (StatusOf(told), script.Remaining, script.Requests.Count));
        Assert.Contains("Costa 200 euro.", SaidBy(told, "casazen"));
        Assert.Contains("\"nightlyRate\"", script.Requests[2].Messages[^1].Content);
        Assert.DoesNotContain(FormOpen, script.Requests[2].System);
    }

    [PostgresFact]
    public async Task Function_ThatOnlySaysWhatIsMissing_IsGivenItByTheCode()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var script = Thinks(
            Understood("action", "Prenotare un transfer", functions: [BookTransferTool.Name], once: true), new Call(BookTransferTool.Name, new { }),
            new Call(BookTransferTool.Name, new { propertyId = world.Navigli.Id, arrival = From, adults = 3, channel = "airbnb", total = 45.5, note = "Hanno due biciclette" }));

        var request = await StartAsync(client, "prenota un transfer");
        List<string> kinds = [];
        foreach (var answer in new[] { "Navigli", $"{From:dd/MM/yyyy}", "12", "tre", "airbnb", "45,50 euro", Email, "hanno due biciclette" })
        {
            kinds.Add(request.GetProperty("question").GetProperty("kind").GetString()!);
            request = await AnswerAsync(client, request, answer);
        }

        // Twelve are more than the function takes: the same check it has says so, and the question comes back.
        Assert.Equal(["property", "date", "text", "text", "choice", "amount", "text", "text"], kinds);
        Assert.Equal("asking", StatusOf(request));
        Assert.Empty(Factory.Work.Of(world.OrgId));
        Assert.Equal(("done", 3), (StatusOf(await AnswerAsync(client, request, "yes")), script.Requests.Count));
        var (_, call) = Assert.Single(Factory.Work.Of(world.OrgId));
        Assert.Equal((world.Navigli.Id, 3, "airbnb", 45.5m, Email), (
            call.Input.GetProperty("propertyId").GetGuid(), call.Input.GetProperty("adults").GetInt32(), call.Input.GetProperty("channel").GetString(), call.Input.GetProperty("total").GetDecimal(),
            call.Input.GetProperty("guestEmail").GetString()));
        Assert.All(Factory.Mind.Sent, sent => Assert.DoesNotContain("larocca", sent, StringComparison.OrdinalIgnoreCase));
    }

    private static string QuestionTextOf(JsonElement request) => request.GetProperty("question").GetProperty("text").GetString()!;

    private async Task<JsonElement> AnswerAllAsync(HttpClient client, JsonElement request, params string[] answers)
    {
        foreach (var answer in answers)
            request = await AnswerAsync(client, request, answer);
        return request;
    }

    private async Task<List<Booking>> StaysAsync(Property house)
    {
        List<Booking> stays = [];
        await Factory.WithDbAsync(async db => stays = await db.Bookings.IgnoreQueryFilters().AsNoTracking().Include(stay => stay.Guest).Where(stay => stay.PropertyId == house.Id).ToListAsync());
        return stays;
    }
}
