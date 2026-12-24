using Casazen.Core.Routines.Models;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoRoutineRequestTemplate> RoutineRequestExamples { get; } =
    [
        new(
            "Invia il link per il portale ospiti automaticamente dopo la conferma della prenotazione",
            """
            {"outcome":"proposal","routine":{"name":"Link del portale ospiti (TEST)","summary":"Quando una prenotazione è confermata, manda all'ospite il link del portale ospiti.",
            "event":"BookingConfirmed","property":null,"channels":[],
            "actions":[{"type":"MessageToGuest","language":"it","body":"Ciao {{guest_name}}, qui trovi tutto per il tuo soggiorno: {{guest_portal_link}} (TEST)"}],"notCovered":null}}
            """,
            RoutineProposalOutcome.Proposal, null, Scenario.RoutineProposals),
        new(
            "Se un ospite vuole aggiungere una notte, controlla se è libera, manda il preventivo dal portale ospiti con una email e, quando accetta, allunga il soggiorno",
            """
            {"outcome":"proposal","routine":{"name":"Notti in più (TEST)","summary":"Quando un ospite chiede altre notti dal portale ospiti, applica la modifica se le date sono libere e il prezzo è quello accettato.",
            "event":"StayChangeRequested","property":null,"channels":[],
            "actions":[{"type":"ApplyStayChange","kinds":["Extend"],"maxExtraNights":null,"maxPriceDrop":null}],"notCovered":null}}
            """,
            RoutineProposalOutcome.Proposal, null, Scenario.RoutineProposals),
        new(
            "Se un fornitore rifiuta un lavoro, avvisa il team e aggiungi l'attività di trovarne un altro entro oggi",
            """
            {"outcome":"proposal","routine":{"name":"Fornitore da sostituire (TEST)","summary":"Quando un fornitore rifiuta un lavoro per un soggiorno, avvisa il team e aggiunge l'attività di trovarne un altro.",
            "event":"SupplierJobDeclined","property":null,"channels":[],
            "actions":[{"type":"NotifyTeam"},{"type":"CreateActivity","text":"Trova un altro fornitore (TEST)","dueInDays":0}],"notCovered":null}}
            """,
            RoutineProposalOutcome.Proposal, null, Scenario.RoutineProposals),
        new(
            "Se la pulizia è in ritardo, avvisa chi lavora sull'immobile",
            """
            {"outcome":"proposal","routine":{"name":"Pulizia in ritardo (TEST)","summary":"Quando una pulizia doveva finire da più di un'ora e nessuno l'ha segnata, avvisa lo staff dell'immobile.",
            "event":"CleaningOverdue","property":null,"channels":[],"actions":[{"type":"NotifyStaff"}],"notCovered":null}}
            """,
            RoutineProposalOutcome.Proposal, null, Scenario.RoutineProposals),
        new(
            "Scrivi agli ospiti prima dell'arrivo",
            """{"outcome":"question","message":"Quanti giorni prima dell'arrivo?","options":["Un giorno prima","Tre giorni prima"]}""",
            RoutineProposalOutcome.Question, null, Scenario.RoutineProposals),
        new(
            "Paga i fornitori in automatico quando confermano il lavoro",
            """
            {"outcome":"impossible","reason":"supplier_payment","message":"Una routine non può pagare i fornitori.","options":["Avvisa il team quando un fornitore finisce un lavoro"]}
            """,
            RoutineProposalOutcome.Impossible, RoutineRefusalReason.SupplierPayment, Scenario.RoutineProposals),
        new(
            "Ho troppe attività da fare, possiamo automatizzarne qualcuna?",
            """{"outcome":"recurring"}""",
            RoutineProposalOutcome.Recurring, null, Scenario.RoutineProposals),
    ];
}

/// <param name="Answer">The answer the AI is expected to give, read by the same code that reads the real one.</param>
public sealed record DemoRoutineRequestTemplate(
    string Text, string Answer, RoutineProposalOutcome Outcome, RoutineRefusalReason? Reason, string Scenario);
