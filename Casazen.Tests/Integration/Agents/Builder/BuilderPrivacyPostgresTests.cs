using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Agents.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>The real model of the app in front of a provider that keeps what it was sent: names and contacts never leave, and what stands for them never reaches the person.</summary>
public partial class BuilderPrivacyPostgresTests(AgentBuilderWireFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderWireFactory>
{
    private AgentProviderWire Wire { get; } = factory.Wire;

    [PostgresFact]
    public async Task NewGuest_IsAPlaceholderForTheProviderAndANameForThePersonAndTheFunction()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Wire.Start(
            body => Understood("action", $"Creare una prenotazione per {After(body, "prenotazione per ")}", names: [("guest", After(body, "prenotazione per "))],
                question: Ask($"In quale casa dorme {After(body, "prenotazione per ")}?", "house")),
            _ => Understood("action", "Creare una prenotazione per guest_1", question: Ask("Che email ha guest_1?")),
            _ => Understood("action", "Creare una prenotazione per guest_1 con email_1"),
            body => new Call("sample.create_booking", new { houseId = world.Navigli.Id, guestName = Hidden().Match(body[body.LastIndexOf("guest_1", StringComparison.Ordinal)..]) is { Success: true } hidden ? hidden.Value : Hidden().Match(body).Value, email = "email_1", checkIn = "2027-01-10", checkOut = "2027-01-12", guests = 2 }),
            _ => Done("La prenotazione di guest_1 è pronta."));

        var house = await StartAsync(client, "Crea una prenotazione per Luca La Rocca");
        var email = await AnswerAsync(client, house, KeyOf(house, "Casa Navigli (TEST)"));
        var confirm = await AnswerAsync(client, email, "luca.larocca@example.com");
        var done = await AnswerAsync(client, confirm, "yes");

        Assert.Equal("In quale casa dorme Luca La Rocca?", house.GetProperty("question").GetProperty("text").GetString());
        Assert.Equal("Che email ha Luca La Rocca?", email.GetProperty("question").GetProperty("text").GetString());
        Assert.Contains("La prenotazione di Luca La Rocca è pronta.", SaidBy(done, "casazen"));
        var (_, call) = Assert.Single(Factory.Work.Of(world.OrgId));
        Assert.Equal(("Luca La Rocca", "luca.larocca@example.com"), (call.Input.GetProperty("guestName").GetString(), call.Input.GetProperty("email").GetString()));
        Assert.Equal(5, Wire.Bodies.Count);
        Assert.All(Wire.Bodies, body => Assert.DoesNotMatch(@"(?i)rocca|example\.com", body));
        Assert.Empty(Hidden().Matches((await StoredAsync(IdOf(done))).StateJson));
    }

    [PostgresFact]
    public async Task Booking_WhoseDataAreAskedByTheCode_TellsTheProviderNeitherTheGuestNorTheirContacts()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var from = DateOnly.FromDateTime(Now).AddDays(20);
        Wire.Start(
            body => Understood("action", "Creare una prenotazione per guest_1", names: [("guest", After(body, "prenotazione per "))], functions: [BookingsCreateTool.Name], once: true),
            _ => new Call(BookingsCreateTool.Name, new { }),
            _ => new Call(BookingsCreateTool.Name, new { propertyId = world.Navigli.Id, checkIn = from, nights = 2, adults = 3, channel = "direct", priceKind = "agreed", total = 300 }));

        var request = await StartAsync(client, "Crea una prenotazione per Luca La Rocca");
        foreach (var answer in new[] { world.Navigli.Id.ToString(), $"{from:yyyy-MM-dd}", "2", "in due", "diretta", "va bene", "luca.larocca@example.com, 333 1234567", "no aspetta, sono in tre e il totale è 300", "yes" })
            request = await AnswerAsync(client, request, answer);

        Assert.Equal(("done", 3), (StatusOf(request), Wire.Bodies.Count));
        Assert.All(Wire.Bodies, body => Assert.DoesNotMatch(@"(?i)rocca|example\.com|1234567", body));
        await Factory.WithDbAsync(async db =>
        {
            var stay = await db.Bookings.IgnoreQueryFilters().Include(booking => booking.Guest).SingleAsync(booking => booking.PropertyId == world.Navigli.Id);
            Assert.Equal(("Luca", "La Rocca", "luca.larocca@example.com", "333 1234567", 3, 300m), (stay.Guest.FirstName, stay.Guest.LastName, stay.Guest.Email, stay.Guest.PhoneNumber, stay.NumberOfGuests, stay.TotalPrice));
        });
    }

    [PostgresFact]
    public async Task Flow_IsKeptWithTheNamesAndNeverWithAPlaceholder()
    {
        var world = await WorldAsync(withCleaning: false);
        var client = Client(world.OwnerId);
        Wire.Start(
            body => Understood("automation", $"Dopo ogni partenza chiedere a {After(body, "chiedi a ")} di pulire", names: [("supplier", After(body, "chiedi a "))], starts: ["checkoutOccurred"], functions: ["supplier.request"]),
            body =>
            {
                var name = After(body, "chiedi a ");
                return Flow($"Pulizie di {name}", $"Dopo ogni partenza chiede a {name} di pulire.",
                    [Confirm("si", $"Chiedo a {name}?"), Script("chiedi", $"Chiede a {name}.", AskFirstSupplier, ["supplier.request"], ["si"])], [On("checkoutOccurred")]);
            });

        var proposal = await StartAsync(client, "Dopo ogni partenza chiedi a Marco Riva TEST di pulire");
        var done = await ConfirmAsync(client, await ConfirmAsync(client, proposal, "create"), "create", "ask");

        Assert.Equal("Pulizie di Marco Riva TEST", proposal.GetProperty("proposal").GetProperty("name").GetString());
        Assert.Equal("done", StatusOf(done));
        Assert.All(Wire.Bodies, body => Assert.DoesNotContain("Marco Riva", body, StringComparison.OrdinalIgnoreCase));
        await Factory.WithDbAsync(async db =>
        {
            var id = done.GetProperty("result").GetProperty("flowId").GetGuid();
            var flow = await db.AgentFlows.IgnoreQueryFilters().SingleAsync(row => row.Id == id);
            var version = await db.AgentFlowVersions.IgnoreQueryFilters().SingleAsync(row => row.FlowId == id);
            var script = await db.AgentScripts.IgnoreQueryFilters().SingleAsync(row => row.FlowVersionId == version.Id);
            var kept = string.Join('\n', flow.Name, version.DefinitionJson, script.Code, script.Explanation);
            Assert.Empty(Hidden().Matches(kept));
            Assert.Contains("Chiedo a Marco Riva TEST?", kept);
            Assert.Contains(world.MarcoRiva.ToString("D"), script.Code);
        });
    }

    // The placeholder the provider reads after these words of the person.
    private static string After(string body, string words)
    {
        var from = body.LastIndexOf(words, StringComparison.Ordinal) + words.Length;
        var found = Hidden().Match(body, from);
        Assert.True(found.Success && found.Index == from, "The name was not hidden");
        return found.Value;
    }

    [GeneratedRegex(@"\[(?:ospite|fornitore|proprietario|persona)_\d+(?:_\d+)?\]")]
    private static partial Regex Hidden();
}

/// <summary>A provider at the other end of the wire: it keeps every body and answers what the test says, looking at what it was sent.</summary>
public sealed class AgentProviderWire : HttpMessageHandler
{
    private ConcurrentQueue<Func<string, object>> _answers = new();

    public ConcurrentQueue<string> Bodies { get; private set; } = new();

    public void Start(params Func<string, object>[] answers) => (_answers, Bodies) = (new(answers), new());

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = Regex.Unescape(await request.Content!.ReadAsStringAsync(cancellationToken));
        Bodies.Enqueue(body);
        if (!_answers.TryDequeue(out var next))
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);

        object message = next(body) switch
        {
            Call call => new { role = "assistant", tool_calls = new[] { new { id = "call_1", type = "function", function = new { name = call.Tool, arguments = JsonSerializer.Serialize(call.Input) } } } },
            var answer => new { role = "assistant", content = JsonSerializer.Serialize(answer) },
        };
        var reply = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message } }, usage = new { prompt_tokens = 90, completion_tokens = 10 } });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
    }
}

public sealed class AgentBuilderWireFactory : AgentBuilderFactory
{
    public AgentProviderWire Wire { get; } = new();

    protected override void ConfigureModel(IServiceCollection services)
    {
        services.RemoveAll<IAgentModel>();
        services.AddAgentModel();
        var options = new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = "sk-test", Model = "wire-model", OpenAiBaseUrl = "https://ai.example/v1" };
        var settings = new Mock<IAiRuntimeSettings>();
        settings.Setup(service => service.GetEffectiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(options);
        services.RemoveAll<IAiRuntimeSettings>();
        services.AddSingleton(settings.Object);
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => Wire));
    }
}
