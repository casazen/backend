using Casazen.Core.Agents.Contracts;
using Casazen.Core.Cleaning;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Tests.Integration.Agents.CleaningEnd;
using static Casazen.Tests.Integration.Agents.SupplierAnswer;
using static Casazen.Tests.Integration.Agents.SupplierWork;

namespace Casazen.Tests.Integration.Agents;

/// <summary>
/// Sixty cleanings between two stays. Unless a case says otherwise: guests out at 10 and in at 15 on the same day, the automation opens two days before, the usual supplier costs 50 €,
/// the other two answer 45 € and 55 €, the limit is 60 €.
/// </summary>
internal static class CleaningScenarios
{
    private const string OverLimit = AgentReasons.ToolAmountOverLimit;
    private const string AsksPerson = AgentReasons.AiAsksPerson;

    private static readonly SupplierPlan Silent = new(Ignores);
    private static readonly SupplierPlan No = new(Refuses);

    public static IReadOnlyList<CleaningScenario> All { get; } =
    [
        // The supplier says yes.
        new("risponde subito", Ready),
        new("risponde solo dopo il sollecito", Ready) { A = new(Accepts) { OnlyIfReminded = true, AnswersAfter = 10 } },
        new("nessuno arriva dopo", Ready) { NextArrival = null, GuestTold = false },
        new("arrivo il giorno dopo", Ready) { NextArrival = 1, GuestTold = false },
        new("arrivo anticipato concordato, c'è tempo", Ready) { Events = [On(-1, 12, world => world.ArriveEarlierAsync(new TimeOnly(13, 0)))] },
        new("a chi arriva non si può scrivere", Ready) { NextGuestCannotBeReached = true, GuestTold = false },
        new("pulisce la squadra interna", Ready) { TeamCleans = true, Events = [On(0, 12, world => world.TeamFinishesAsync())] },
        new("richiesta già fatta dalla persona", Ready) { Before = world => world.HostAsksAsync('A') },
        new("lavoro finito con mezz'ora di ritardo", Ready) { A = new(Accepts) { Overrun = 25 } },

        // The supplier says no, or nothing.
        new("rifiuta la prima", Ready) { A = No },
        new("rifiutano le prime due", Ready) { A = No, B = No },
        new("rifiutano tutte, decide la persona", LeftToPerson)
        {
            A = No, B = No, C = No, Person = Answers((AsksPerson, PersonReply.Says("Ci penso io"))), Questions = [AsksPerson],
        },
        new("rifiuta l'unica disponibile", LeftToPerson) { A = No, B = null, C = null, Questions = [AsksPerson] },
        new("accetta e poi rinuncia", Ready) { A = new(Accepts) { LeavesAfter = 180 } },
        new("rinuncia la mattina del lavoro", LeftToPerson) { A = new(Accepts) { LeavesAfter = 47 * 60 }, B = Silent, C = Silent, Questions = [CleaningAtRiskCheck.Name] },
        new("non risponde la prima", Ready) { A = Silent },
        new("non rispondono le prime due", LeftToPerson) { A = Silent, B = Silent },
        new("non risponde l'unica disponibile", LeftToPerson) { A = Silent, B = null, C = null, Questions = [AsksPerson] },
        new("la piattaforma chiude la richiesta senza risposta", Ready) { A = Silent, Events = [On(-2, 12, world => world.PlatformClosesUnansweredAsync())] },
        new("la persona ha già sollecitato", Ready)
        {
            A = Silent, Before = world => world.HostAsksAsync('A'), Events = [new(new Moment(-2, 10, 30), world => world.HostRemindsAsync())],
        },
        new("fornitore eliminato prima di iniziare", Ready) { Before = world => world.SuspendAsync('A') },
        new("fornitore eliminato dopo aver accettato", Ready) { Events = [On(-1, 12, world => world.SuspendAsync('A'))] },

        // The price.
        new("accetta a un prezzo suo, entro il limite", Ready) { A = new(TakesItAtItsPrice) { Price = 55 } },
        new("accetta a un prezzo suo, la persona dice sì", Ready) { A = new(TakesItAtItsPrice) { Price = 80 }, Person = Answers((OverLimit, PersonReply.Yes)), Questions = [OverLimit] },
        new("accetta a un prezzo suo, la persona dice no", Ready)
        {
            A = new(TakesItAtItsPrice) { Price = 80 },
            Person = Answers((OverLimit, PersonReply.No), (CleaningToolCodes.ReplaceAccepted, PersonReply.Yes)),
            Questions = [OverLimit, CleaningToolCodes.ReplaceAccepted],
        },
        new("preventivo oltre il limite, la persona dice sì", Ready) { A = No, B = Price(90), Person = Answers((OverLimit, PersonReply.Yes)), Questions = [OverLimit] },
        new("preventivo oltre il limite, la persona dice no", Ready) { A = No, B = Price(90), Person = Answers((OverLimit, PersonReply.No)), Questions = [OverLimit] },
        new("preventivo oltre il limite, la persona cambia il massimo", Ready)
        {
            A = No, B = Price(90), Person = Answers((OverLimit, PersonReply.AtMost(60))), Questions = [OverLimit],
        },
        new("preventivo oltre il limite, nessuno risponde", LeftToPerson) { A = No, B = Price(90), Questions = [OverLimit] },
        new("preventivo cambiato mentre la persona decide", Ready)
        {
            A = No,
            B = Price(90),
            Person = Answers((OverLimit, PersonReply.Yes with { After = 60 })),
            Events = [new(new Moment(-2, 11, 10), world => world.SupplierChangesPriceAsync('B', 70))],
            Questions = [OverLimit, OverLimit],
        },
        new("prezzo concordato oltre il limite, la persona dice sì", Ready) { AgreedPrice = 75, Person = Answers((OverLimit, PersonReply.Yes)), Questions = [OverLimit] },
        new("prezzo concordato oltre il limite, la persona dice no", Ready) { AgreedPrice = 75, Person = Answers((OverLimit, PersonReply.No)), Questions = [OverLimit] },
        new("flusso senza limite di spesa", Ready) { Limit = null, Person = Answers((OverLimit, PersonReply.Yes)), Questions = [OverLimit] },
        new("fornitore che si paga con la carta", LeftToPerson)
        {
            A = new(Accepts) { FromMarketplace = true }, B = null, C = null, Person = Answers((CleaningToolCodes.ChargesCard, PersonReply.No)), Questions = [CleaningToolCodes.ChargesCard, AsksPerson],
        },

        // The stay changes.
        new("il soggiorno si allunga", Ready) { NextArrival = 3, GuestTold = false, Events = [On(-1, 12, world => world.MoveDepartureAsync(1))] },
        new("il soggiorno si allunga e il fornitore è occupato", Ready)
        {
            NextArrival = 3, GuestTold = false, Events = [On(-1, 12, async world => { await world.FillAgendaAsync('A', new Moment(1, 9)); await world.MoveDepartureAsync(1); })],
            Person = Answers((CleaningToolCodes.ReplaceAccepted, PersonReply.Yes)), Questions = [CleaningToolCodes.ReplaceAccepted],
        },
        new("il soggiorno si accorcia", Ready) { GuestTold = false, Events = [On(-2, 12, world => world.MoveDepartureAsync(-1))] },
        new("il soggiorno viene cancellato", Stopped) { Events = [On(-1, 12, world => world.CancelStayAsync())] },
        new("il soggiorno viene cancellato prima della risposta", Stopped) { A = Silent, Events = [new(new Moment(-2, 10, 30), world => world.CancelStayAsync())] },
        new("partenza più tardi, c'è ancora tempo", Ready) { Events = [On(-1, 12, world => world.LeaveLaterAsync(new TimeOnly(12, 0)))] },
        new("partenza più tardi, non c'è più tempo", LeftToPerson)
        {
            Events = [On(-1, 12, world => world.LeaveLaterAsync(new TimeOnly(13, 0)))], Person = Answers((AsksPerson, PersonReply.Says("Sposto io l'arrivo"))), Questions = [AsksPerson],
        },
        new("arriva una prenotazione per lo stesso giorno", Ready) { NextArrival = null, Events = [On(-1, 12, world => world.BookNextStayAsync(0))] },
        new("chi doveva arrivare cancella", Ready) { GuestTold = false, Events = [On(-1, 12, world => world.CancelNextStayAsync())] },
        new("propone un altro orario che va bene", Ready) { A = new(OffersTime) { OtherTime = new Moment(0, 11) } },
        new("propone un altro orario troppo tardi", Ready) { A = new(OffersTime) { OtherTime = new Moment(0, 16) } },

        // The end of the work.
        new("foto mancanti, la persona accetta", Ready)
        {
            A = new(Accepts) { Work = WithoutPhotos }, Person = Answers((CleaningCaseCodes.PhotosMissing, PersonReply.Yes)), Questions = [CleaningCaseCodes.PhotosMissing],
        },
        new("foto mancanti, la persona va a vedere", LeftToPerson)
        {
            A = new(Accepts) { Work = WithoutPhotos }, Person = Answers((CleaningCaseCodes.PhotosMissing, PersonReply.No)), Questions = [CleaningCaseCodes.PhotosMissing],
        },
        // The question the flows already ask for the photos is the one for the list too: a flow written before the list was looked at asks it as well.
        new("lista non completa, la persona accetta", Ready)
        {
            A = new(Accepts) { Work = ListNotComplete }, Person = Answers((CleaningCaseCodes.PhotosMissing, PersonReply.Yes)), Questions = [CleaningCaseCodes.PhotosMissing],
        },
        new("lista non completa, la persona va a vedere", LeftToPerson)
        {
            A = new(Accepts) { Work = ListNotComplete }, Person = Answers((CleaningCaseCodes.PhotosMissing, PersonReply.No)), Questions = [CleaningCaseCodes.PhotosMissing],
        },
        new("chiude il lavoro solo quando glielo si chiede", Ready) { A = new(Accepts) { Work = ClosesWhenAsked } },
        new("non chiude mai il lavoro", LeftToPerson) { A = new(Accepts) { Work = NeverCloses }, Questions = [CleaningAtRiskCheck.Name] },

        // Little time.
        new("tutto il giorno della partenza", Ready) { Start = new Moment(0, 10) },
        new("il giorno della partenza nessuno risponde", LeftToPerson) { Start = new Moment(0, 10), A = Silent, B = Silent, C = Silent, Questions = [CleaningAtRiskCheck.Name] },
        new("il fornitore accetta mentre la persona viene avvisata", Ready) { Start = new Moment(0, 10), A = new(Accepts) { AnswersAfter = 70 }, Questions = [CleaningAtRiskCheck.Name] },
        new("parte quando non c'è più tempo", LeftToPerson) { Start = new Moment(0, 13), Questions = [AsksPerson] },

        // The engine.
        new("lo stesso evento arriva due volte", Ready)
        {
            Workers = 3, Events = [new(new Moment(-2, 10, 5), world => world.TriggerAsync(48)), On(-1, 10, world => world.TriggerAsync(24)), On(0, 10, world => world.CheckOutAsync())],
        },
        new("un evento arriva a lavoro finito", Ready) { Events = [On(0, 16, world => world.CheckOutAsync())] },
        new("la persona prende il caso, poi lo ridà", Ready)
        {
            A = new(Refuses) { AnswersAfter = 30 },
            Events = [new(new Moment(-2, 10, 5), world => world.PersonTakesOverAsync()), On(-1, 10, world => world.TriggerAsync(24))],
            Person = Answers((CleaningToolCodes.TakenOver, PersonReply.Yes)),
            Questions = [CleaningToolCodes.TakenOver],
        },
        new("la persona prende il caso e lo tiene", LeftToPerson)
        {
            A = new(Refuses) { AnswersAfter = 30 },
            Events = [new(new Moment(-2, 10, 5), world => world.PersonStopsAsync()), On(-1, 10, world => world.TriggerAsync(24))],
            Person = Answers((CleaningToolCodes.TakenOver, PersonReply.No)),
            Questions = [CleaningToolCodes.TakenOver],
        },
        new("l'AI inventa un fornitore", Ready) { InOwnWords = true, Fault = ModelFault.InventsSupplier },
        new("l'AI inventa un prezzo", Ready) { A = No, InOwnWords = true, Fault = ModelFault.InventsPrice },
        new("l'AI inventa un orario", Ready) { InOwnWords = true, Fault = ModelFault.InventsHour },
        new("l'AI ripete la stessa lettura", LeftToPerson) { InOwnWords = true, Fault = ModelFault.RepeatsItself },
        new("l'AI risponde male, poi bene", Ready) { InOwnWords = true, Fault = ModelFault.WritesBadArguments },
        new("l'AI chiede uno strumento che non ha", Ready) { InOwnWords = true, Fault = ModelFault.ReachesForOtherTools },
        new("l'AI dice fatto senza fare", Ready) { InOwnWords = true, Fault = ModelFault.SaysDoneTooSoon },
        new("l'AI non risponde una volta", Ready) { InOwnWords = true, Fault = ModelFault.StopsOnce },
        new("l'AI non risponde mai", LeftToPerson) { InOwnWords = true, Fault = ModelFault.NeverAnswers },
        new("il credito AI è finito", LeftToPerson) { InOwnWords = true, Fault = ModelFault.OutOfCredit },
        new("il credito AI è finito, ma bastano le regole", Ready) { InOwnWords = false, Fault = ModelFault.OutOfCredit },
        new("rifiuta la prima e l'AI non risponde mai", Ready) { A = No, InOwnWords = false, Fault = ModelFault.NeverAnswers },
    ];

    private static SupplierPlan Price(decimal amount) => new(SendsPrice) { Price = amount };

    private static CaseEvent On(int day, int hour, Func<CleaningSimulation, Task> happens) => new(new Moment(day, hour), happens);

    private static Dictionary<string, PersonReply> Answers(params (string Code, PersonReply Reply)[] replies) => replies.ToDictionary(row => row.Code, row => row.Reply);
}
