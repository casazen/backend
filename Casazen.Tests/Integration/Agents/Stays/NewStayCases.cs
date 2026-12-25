using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <param name="Field">What the person is asked: one of <see cref="NewStayPolicy.Questions"/>, or the code of a confirmation.</param>
internal sealed record Exchange(string Field, PersonReply? Reply);

internal sealed record MadeStay(int From, int To)
{
    public string House { get; init; } = "Casa Limone";

    public int Guests { get; init; } = 2;

    public string FirstName { get; init; } = "Luca";

    public string LastName { get; init; } = "La Rocca";

    /// <summary>The total the person agreed with the guest, or <c>null</c> for the one CasaZen works out.</summary>
    public decimal? Total { get; init; }

    public string? Phone { get; init; }

    public BookingSource? Portal { get; init; }

    public IReadOnlyList<int>? Ages { get; init; }
}

/// <param name="Request">What the person asks. «{10}» is the day ten days after the case begins, «{email}» the address of the guest.</param>
internal sealed record NewStayCase(string Name, string Request)
{
    public ProviderFault Fault { get; init; }

    public Action<Property>? House { get; init; }

    public Func<StaySimulation, Task>? Before { get; init; }

    public IReadOnlyList<Exchange> Dialog { get; init; } = [];

    /// <summary>What the person keeps answering when a case has no end of its own.</summary>
    public Func<string, PersonReply?>? Always { get; init; }

    public MadeStay? Made { get; init; }

    public int? Found { get; init; }

    public string? Page { get; init; }

    public AgentRunStatus End { get; init; } = AgentRunStatus.Done;

    public string? EndCode { get; init; }

    public override string ToString() => Name;
}

internal static class NewStayCases
{
    private const string Dates = "dates";
    private const string OnlyName = "Crea una prenotazione a nome di Luca La Rocca.";
    private const string Everything = "Crea una prenotazione a nome di Luca La Rocca. Casa Limone, dal {10} al {13}, 2 adulti, prenotazione diretta.";

    private static readonly MadeStay Asked = new(10, 13);
    private static readonly Exchange House = new(NewStayFields.House, PersonReply.Says("Casa Limone."));
    private static readonly Exchange PriceIsRight = new(NewStayFields.Price, PersonReply.Says("Va bene."));
    private static readonly Exchange Email = new(NewStayFields.Email, PersonReply.Says("{email}"));
    private static readonly Exchange Create = new(BookingsCreateTool.Name, PersonReply.Yes);

    public static IReadOnlyList<NewStayCase> All { get; } =
    [
        Made("solo il nome: il resto è a domande", OnlyName,
            House, new(NewStayFields.CheckIn, PersonReply.Says("Arrivano il {10}.")), new(NewStayFields.CheckOut, PersonReply.Says("Restano 3 notti.")), new(NewStayFields.Guests, PersonReply.Says("2 adulti.")),
            PriceIsRight, new(NewStayFields.Channel, PersonReply.Says("È una prenotazione diretta.")), Email, Create),
        Made("c’è già tutto nella richiesta", Everything, PriceIsRight, Email, Create),
        Made("manca il nome", "Crea una prenotazione per Casa Limone, dal {10} al {13}, 2 adulti, prenotazione diretta.",
            PriceIsRight, new(NewStayFields.GuestName, PersonReply.Says("Si chiama Luca La Rocca.")), Email, Create),
        Made("il prezzo è concordato", Everything, new(NewStayFields.Price, PersonReply.Says("Abbiamo concordato 250 euro.")), Email, Create) with { Made = Asked with { Total = 250m } },
        Made("notti di un altro ospite, altre date", Everything, new(Dates, PersonReply.Says("Allora dal {14} al {17}.")), PriceIsRight, Email, Create) with
        {
            Before = world => world.AddStayAsync(world.HouseId, 11, 14),
            Made = new MadeStay(14, 17),
        },
        Made("notti di un altro ospite, altra casa", Everything, new(Dates, PersonReply.Says("Casa Vento, stesse date.")), PriceIsRight, Email, Create) with
        {
            Before = async world =>
            {
                await world.AddHouseAsync("Casa Vento", house => house.NightlyRate = 120m);
                await world.AddStayAsync(world.HouseId, 11, 14);
            },
            Made = Asked with { House = "Casa Vento" },
        },
        Made("notti occupate da un calendario", Everything, new(Dates, PersonReply.Says("Allora dal {20} al {23}.")), PriceIsRight, Email, Create) with
        {
            Before = world => world.BlockNightsAsync(12, 15),
            Made = new MadeStay(20, 23),
        },
        Made("completa la prenotazione di un portale", "Crea una prenotazione a nome di Luca La Rocca. Casa Limone, dal {10} al {13}, 2 adulti, arriva da Airbnb.", PriceIsRight, Email, Create) with
        {
            Before = world => world.BlockNightsAsync(10, 13),
            Made = Asked with { Portal = BookingSource.Airbnb },
        },
        NotMade("il portale manda da solo le sue prenotazioni", "Crea una prenotazione a nome di Luca La Rocca. Casa Limone, dal {10} al {13}, 2 adulti, arriva da Airbnb.", AgentReasons.AiRejected,
            PriceIsRight, Email),
        Made("sono troppi per la casa", "Crea una prenotazione a nome di Luca La Rocca. Casa Limone, dal {10} al {13}, 6 adulti, prenotazione diretta.",
            new(NewStayFields.Guests, PersonReply.Says("Allora 4 adulti.")), PriceIsRight, Email, Create) with { Made = Asked with { Guests = 4 } },
        Made("ci sono bambini", "Crea una prenotazione a nome di Luca La Rocca. Casa Limone, dal {10} al {13}, 2 adulti e 2 bambini, prenotazione diretta.",
            new(NewStayFields.ChildrenAges, PersonReply.Says("Hanno 5 e 8 anni.")), PriceIsRight, Email, Create) with { Made = Asked with { Guests = 4, Ages = [5, 8] } },
        Made("la persona corregge l’email", Everything, PriceIsRight, new(NewStayFields.Email, PersonReply.Says("vecchio.indirizzo@example.com, anzi no: {email}")), Create),
        Made("la persona dà anche il telefono", Everything, PriceIsRight, new(NewStayFields.Email, PersonReply.Says("{email}, telefono {phone}")), Create) with
        {
            Made = Asked with { Phone = StaySimulation.GuestPhone },
        },
        NotMade("no al riepilogo", Everything, AgentReasons.AiRejected, PriceIsRight, Email, new(BookingsCreateTool.Name, PersonReply.No)),
        NotMade("nessuna risposta al riepilogo", Everything, AgentReasons.ConfirmExpired, PriceIsRight, Email, new(BookingsCreateTool.Name, null)),
        NotMade("la persona continua da sola", OnlyName, AgentReasons.TakenOver, new Exchange(NewStayFields.House, PersonReply.No)),
        Made("le date sono passate", "Crea una prenotazione a nome di Luca La Rocca. Casa Limone, dal {-5} al {-2}, 2 adulti, prenotazione diretta.",
            new(NewStayFields.CheckIn, PersonReply.Says("Arrivano il {10}. Partono il {13}.")), PriceIsRight, Email, Create),
        Made("sotto il minimo di notti", Everything, PriceIsRight, Email, new(NewStayCodes.BelowMinimum, PersonReply.Yes)) with { House = house => house.MinNights = 4 },
        Made("un ospite che CasaZen conosce già", $"Crea una prenotazione a nome di {StaySimulation.GuestFirstName} {StaySimulation.GuestLastName}. Casa Limone, dal {{20}} al {{23}}, 2 adulti, prenotazione diretta.",
            PriceIsRight, Email, Create) with
        {
            Before = world => world.AddGuestStayAsync(),
            Made = new MadeStay(20, 23) { FirstName = StaySimulation.GuestFirstName, LastName = StaySimulation.GuestLastName },
        },
        Made("il prezzo cambia prima del sì", Everything,
            PriceIsRight, Email, new(BookingsCreateTool.Name, PersonReply.Yes with { Meanwhile = world => world.ChangeHouseAsync(house => house.NightlyRate = 150m) }), PriceIsRight, Create),
        Made("le notti vanno ad altri prima del sì", Everything,
            PriceIsRight, Email, new(BookingsCreateTool.Name, PersonReply.Yes with { Meanwhile = world => world.AddStayAsync(world.HouseId, 11, 14) }), new(Dates, PersonReply.Says("Allora dal {20} al {23}.")), Create) with
        {
            Made = new MadeStay(20, 23),
        },

        Listed("prossimi 7 giorni", "Dammi l’elenco delle prenotazioni in arrivo nei prossimi 7 giorni.", 2, "f_arrival={0}..{7}"),
        Listed("un canale tra due date", "Dammi l’elenco delle prenotazioni di Airbnb in arrivo dal {0} al {20}.", 1, "f_channel=Airbnb"),
        Listed("le cancellate", "Dammi l’elenco delle prenotazioni cancellate.", 1, "chip=cancelled"),
        Listed("i check-in da mandare", "Dammi l’elenco delle prenotazioni con il check-in da mandare.", 3, "f_checkin=toSend"),
        NotMade("chiede di cancellare", "Cancella la prenotazione di Luca La Rocca.", AgentReasons.AiRejected),

        Made("il fornitore sbaglia una volta", Everything, PriceIsRight, Email, Create) with { Fault = ProviderFault.FailsOnce },
        Made("argomenti sbagliati una volta", Everything, PriceIsRight, Email, Create) with { Fault = ProviderFault.WritesBadArgumentsOnce },
        Made("prova uno strumento che non ha", Everything, PriceIsRight, Email, Create) with { Fault = ProviderFault.ReachesForOtherTools },
        Made("dice di avere finito senza creare nulla", Everything, PriceIsRight, Email, Create) with { Fault = ProviderFault.SaysDoneTooSoon },
        Made("inventa casa, email e prezzo", "Crea una prenotazione a nome di Luca La Rocca, dal {10} al {13}, 2 adulti, prenotazione diretta.", House, PriceIsRight, Email, PriceIsRight, Create) with
        {
            Fault = ProviderFault.Invents,
        },
        NotMade("continua a inventare il prezzo", Everything, null) with
        {
            Fault = ProviderFault.InsistsOnInventing,
            Always = field => field == NewStayFields.Email ? Email.Reply : PriceIsRight.Reply,
        },
        NotMade("il fornitore non risponde", Everything, AgentReasons.AiUnavailable) with { Fault = ProviderFault.NeverAnswers },
        NotMade("il credito è finito", Everything, AgentReasons.AiOutOfCredit) with { Before = world => world.SpendCreditAsync() },
    ];

    private static NewStayCase Made(string name, string request, params Exchange[] dialog) => new(name, request) { Dialog = dialog, Made = Asked };

    private static NewStayCase NotMade(string name, string request, string? code, params Exchange[] dialog) =>
        new(name, request) { Dialog = dialog, End = AgentRunStatus.HandedOver, EndCode = code };

    // Four stays: two arrive this week, one from a portal comes later and one was cancelled.
    private static NewStayCase Listed(string name, string request, int found, string page) => new(name, request)
    {
        Found = found,
        Page = page,
        Before = async world =>
        {
            await world.AddGuestStayAsync(arrival: 2);
            await world.AddStayAsync(world.HouseId, 6, 8);
            await world.AddStayAsync(world.HouseId, 12, 15, stay => stay.Source = BookingSource.Airbnb);
            await world.AddStayAsync(world.HouseId, 25, 27, stay => stay.Status = BookingStatus.Cancelled);
        },
    };
}
