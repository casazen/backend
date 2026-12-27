using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static DemoAgentRoutineFlowTemplate AgentRoutineFlow { get; } = new("pulizia-al-checkout", Scenario.AgentRoutineFlow);

    // Paused: turned on, it would ask the suppliers of the workspace for real work on invented stays.
    public static DemoAgentReadyFlowTemplate AgentCleaningFlow { get; } =
        new("pulizie-tra-soggiorni", "Pulizie tra un soggiorno e l'altro (TEST)", "cleanings-between-stays", MaxAmount: 80m, Scenario.AgentCleaningFlow);

    /// <summary>It counts photos, list and hours without the AI and leaves the payment ready: the person pays. Paused like the one of the cleanings.</summary>
    public static DemoAgentReadyFlowTemplate AgentPayFlow { get; } =
        new("paga-dopo-il-controllo", "Paga il fornitore dopo il controllo (TEST)", "pay-supplier-after-check", MaxAmount: null, Scenario.AgentPayFlow);

    /// <summary>It starts only on request. Its address is confirmed and marked as test data: the engine writes that it would have sent, and nothing leaves CasaZen.</summary>
    public static DemoAgentScriptFlowTemplate AgentArrivalsFlow { get; } = new(
        Key: "arrivi-al-gestionale",
        Name: "Arrivi della settimana al gestionale (TEST)",
        WebhookAddress: "https://hooks.example.com/casazen-test/arrivi",
        ScriptStep: "arrivi",
        ConfirmStep: "conferma",
        Definition: new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal
            {
                Text = "Preparare l'elenco degli arrivi della settimana e, dopo il tuo sì, inviarlo al gestionale di prova.",
                Checks = [AgentFlowPlanner.StepsCompletedCheck],
            },
            Steps =
            [
                new AgentFlowStep { Key = "arrivi", Kind = AgentStepKind.Script, Script = "arrivi", Name = new("Prepara l'elenco degli arrivi", "Prepare the list of arrivals") },
                new AgentFlowStep
                {
                    Key = "conferma",
                    Kind = AgentStepKind.Confirm,
                    After = ["arrivi"],
                    Name = new("Chiedi conferma", "Ask for confirmation"),
                    Message = "Posso inviare gli arrivi della settimana al gestionale di prova?",
                    Input = ["arrivi"],
                },
                new AgentFlowStep
                {
                    Key = "invio",
                    Kind = AgentStepKind.Webhook,
                    After = ["conferma"],
                    When = "step.conferma.ok",
                    Name = new("Invia al gestionale di prova", "Send to the test system"),
                    Target = AgentWebhookTargetKeys.Of("hooks.example.com"),
                    Input = ["arrivi"],
                },
            ],
            Limits = new AgentFlowLimits { MaxSteps = 6 },
        },
        Versions:
        [
            new AgentScriptDraft(
                "arrivi",
                """
                const list = casazen.bookings.arrivals({ days: 7 });
                const arrivals = list.arrivals.map(item => ({
                  property: item.booking.property,
                  day: item.booking.checkIn,
                  guests: item.booking.guests,
                }));
                return {
                  from: list.from,
                  to: list.to,
                  arrivals,
                  summary: arrivals.map(row => `${row.property}: ${row.day}, ospiti ${row.guests}`).join('\n'),
                };
                """,
                "Legge gli arrivi dei prossimi 7 giorni e ne fa un elenco con casa, giorno e numero di ospiti.",
                ["bookings.arrivals"]),
            new AgentScriptDraft(
                "arrivi",
                """
                const list = casazen.bookings.arrivals({ days: 7 });
                const arrivals = list.arrivals.map(item => ({
                  property: item.booking.property,
                  day: item.booking.checkIn,
                  enterFrom: item.enterFrom,
                  guests: item.booking.guests,
                }));
                return {
                  from: list.from,
                  to: list.to,
                  arrivals,
                  summary: arrivals.map(row => `${row.property}: ${row.day} dalle ${row.enterFrom}, ospiti ${row.guests}`).join('\n'),
                };
                """,
                "Legge gli arrivi dei prossimi 7 giorni e ne fa un elenco con casa, giorno, ora di ingresso e numero di ospiti.",
                ["bookings.arrivals"]),
            new AgentScriptDraft(
                "arrivi",
                """
                const list = casazen.bookings.arrivals({ days: 7 });
                const requests = casazen.guests.requests({});
                const open = new Set([...requests.stayChanges, ...requests.extras].map(item => item.bookingId));
                const arrivals = list.arrivals.map(item => ({
                  property: item.booking.property,
                  day: item.booking.checkIn,
                  enterFrom: item.enterFrom,
                  guests: item.booking.guests,
                  openRequest: open.has(item.booking.bookingId),
                }));
                return {
                  from: list.from,
                  to: list.to,
                  arrivals,
                  summary: arrivals
                    .map(row => `${row.property}: ${row.day} dalle ${row.enterFrom}, ospiti ${row.guests}${row.openRequest ? ', richiesta aperta' : ''}`)
                    .join('\n'),
                };
                """,
                "Legge gli arrivi dei prossimi 7 giorni e ne fa un elenco con casa, giorno, ora di ingresso, numero di ospiti e richieste ancora aperte.",
                ["bookings.arrivals", "guests.requests"]),
        ],
        ActiveVersion: 2,
        Scenario.AgentScriptFlow);

    public static DemoAgentWaitingRunTemplate AgentWaitingRun { get; } = new("arrivi-in-attesa", "arrivi-al-gestionale", Days: 7, StartedHoursAgo: 2, Scenario.AgentWaitingRun);

    /// <summary>One version CasaZen turned on by itself, and one that reads more than before and waits for the person.</summary>
    public static IReadOnlyList<DemoAgentNoticeTemplate> AgentUpdateNotices { get; } =
    [
        new(
            "arrivi-al-gestionale",
            AgentFlowNoticeStatus.Applied,
            FromVersion: 1,
            ToVersion: 2,
            HoursAgo: 72,
            Items:
            [
                new AgentNoticeItem(
                    new("Che cosa è successo", "What happened"),
                    new(
                        "CasaZen ha cambiato «Prossimi arrivi» (TEST). Ho adattato il flusso e l'ho provato su 6 casi.",
                        "CasaZen changed «Upcoming arrivals» (TEST). I adapted the flow and tried it on 6 cases.")),
                new AgentNoticeItem(
                    new("Adesso puoi leggere anche l'ora di ingresso di ogni arrivo.", "You can now also read the check-in time of each arrival."),
                    new("Nel passo «Prepara l'elenco degli arrivi»", "In the step «Prepare the list of arrivals»")),
            ],
            Scenario.AgentUpdateNotice),
        new(
            "arrivi-al-gestionale",
            AgentFlowNoticeStatus.Available,
            FromVersion: 2,
            ToVersion: 3,
            HoursAgo: 3,
            Items:
            [
                new AgentNoticeItem(
                    new("Che cosa è successo", "What happened"),
                    new(
                        "CasaZen ha cambiato «Prossimi arrivi» (TEST). La versione nuova del flusso legge anche le richieste degli ospiti: la accendi tu. Intanto il flusso lavora come prima.",
                        "CasaZen changed «Upcoming arrivals» (TEST). The new version of the flow also reads the requests of the guests: you turn it on. Until then the flow works as before.")),
                new AgentNoticeItem(
                    new("Adesso puoi vedere quali arrivi hanno una richiesta ancora aperta.", "You can now see which arrivals have a request that is still open."),
                    new("Nel passo «Prepara l'elenco degli arrivi»", "In the step «Prepare the list of arrivals»")),
            ],
            Scenario.AgentUpdateNotice),
    ];

    public static IReadOnlyList<DemoAgentMemoryTemplate> AgentMemories { get; } =
    [
        new("asciugamani-villa-lago", "villa-lago", "TEST: serve un set di asciugamani in più per ogni ospite.", CheckOutTime: null, Cases: 0, Scenario.AgentMemories),
        new("checkout-villa-lago", "villa-lago", Text: null, CheckOutTime: "11:00", Cases: 4, Scenario.AgentMemories),
    ];

    /// <summary>What the host answered to the Builder once: it is read among the memories, and is the first choice when the same is asked again.</summary>
    public static DemoAgentBuilderAnswerTemplate AgentBuilderAnswer { get; } = new(
        "orario-elenco-arrivi", ["bookings.arrivals"], "A che ora preparo l'elenco degli arrivi? (TEST)", "Alle 8:30", Scenario.AgentBuilderAnswer);

    /// <summary>What CasaZen would notice of a host who raises the prices of the weekend by hand, week after week.</summary>
    public static DemoAgentSuggestionTemplate AgentSuggestion { get; } = new(
        "prezzi-fine-settimana",
        new AutomationPattern(
            OperatorActionCodes.PriceChange, "property", "night-week", [OperatorActionConditions.WeekendNights], OperatorActionConditions.ChoiceUp, Weekday: null, PropertyId: null,
            Count: 6, WindowDays: 30, Consistency: 0.86m),
        Scenario.AgentSuggestion);

    /// <summary>The access is of the kind the person does by hand on the official site: there is no credential to invent.</summary>
    public static DemoAgentSiteTemplate AgentConnectedSite { get; } =
        new("ross1000-lombardia-test", "ross1000-lombardia", "Regione Lombardia (TEST)", ["istat-month"], "villa-lago", Scenario.AgentConnectedSite);

    /// <summary>One more night for a direct stay, at the price of the house. The guest answers from the reserved page: nobody is written to at the reset.</summary>
    public static DemoAgentStayOfferTemplate AgentStayOffer { get; } =
        new("una-notte-in-piu", "origine-sito-casazen", ArrivalDays: 0, DepartureDays: 1, OpenDays: 7, Scenario.AgentStayOffer);

    /// <summary>
    /// The guest of the stay with the offer asked for one more night, and an agent of the ready flow answered with it: the reply in the messages says which agent wrote it and
    /// leads to its run, which waits for the guest. The flow is paused like the other ready ones, so nothing looks again by itself.
    /// </summary>
    public static DemoAgentAnsweredGuestTemplate AgentAnsweredGuest { get; } = new(
        "ospite-risposto-da-un-agente",
        new DemoAgentReadyFlowTemplate("una-notte-in-piu-flusso", "Una notte in più (TEST)", "one-more-night", MaxAmount: null, Scenario.AgentAnsweredGuest),
        "Buongiorno (TEST): possiamo fermarci una notte in più?",
        AskedMinutesBefore: 3,
        Scenario.AgentAnsweredGuest);

    /// <summary>
    /// A person added a question to a routine, so the two are a flow with runs of its own: the «To do» its routine raised says the name of the flow. The stay arrives
    /// tomorrow, when the routine has already worked. The flow is as it is after a pause, and its routine rests with it.
    /// </summary>
    public static DemoAgentFlowTodoTemplate AgentFlowTodo { get; } = new(
        "promemoria-di-un-flusso",
        RoutineKey: "chiavi-prima-dell-arrivo",
        BookingKey: "verifica-confronto-incerto",
        ConfirmStep: "conferma",
        Question: "Le chiavi sono pronte per l'arrivo? (TEST)",
        Reason: "Dopo il promemoria chiede conferma (TEST)",
        MinutesAgo: 90,
        Scenario.AgentFlowTodo);

    /// <summary>It only reads and starts only on request, so it can be on: a proposal is accepted only for a flow that is working.</summary>
    public static DemoAgentImprovedFlowTemplate AgentImprovedFlow { get; } = new(
        Key: "richieste-degli-ospiti",
        Name: "Richieste degli ospiti in ordine (TEST)",
        Definition: new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal { Text = "Sapere quali richieste dell'ospite aspettano ancora una risposta.", Checks = [AgentFlowPlanner.StepsCompletedCheck] },
            Steps =
            [
                new AgentFlowStep
                {
                    Key = "riepilogo",
                    Kind = AgentStepKind.Agent,
                    AgentName = "Richieste degli ospiti",
                    Skills = [AgentSkillNames.GuestRequests],
                    Tools = ["guests.requests", "bookings.get"],
                    Name = new("Prepara il riepilogo", "Prepare the summary"),
                    Message = "Leggi le richieste ancora aperte dell'ospite e prepara un riepilogo breve. Metti prima quella che scade prima.",
                },
            ],
            Loop = new AgentFlowLoop
            {
                Kind = "delegated",
                MaxAiDecisions = 6,
                MaxRevisions = 1,
                OnTransientError = AgentLoopRules.RetryOnce,
                OnFailure = AgentLoopRules.HandOver,
            },
            Limits = new AgentFlowLimits { MaxSteps = 6 },
            Ask = [AgentReasons.ToolAmountOverLimit],
        },
        Scenario.AgentImprovement);

    /// <summary>The improvement of before, accepted and confirmed: the flow already works this way, and the memory «Errori risolti» tells it.</summary>
    public static DemoAgentSolvedErrorTemplate AgentSolvedError { get; } = new(
        Key: "prima-quella-che-scade",
        FlowKey: "richieste-degli-ospiti",
        StepKey: "riepilogo",
        FirstTask: "Leggi le richieste ancora aperte dell'ospite e prepara un riepilogo breve.",
        What: new("Metto prima la richiesta che scade prima.", "I put the request that expires first at the top."),
        Scenario.AgentSolvedError);

    /// <summary>What CasaZen would propose after the same question came back in most of the cases. The results are of the showcase: no model was asked.</summary>
    public static DemoAgentImprovementTemplate AgentImprovement { get; } = new(
        Key: "prima-la-prenotazione",
        FlowKey: "richieste-degli-ospiti",
        StepKey: "riepilogo",
        Task: "Leggi prima la prenotazione: le date del soggiorno e il numero di ospiti sono lì. Poi leggi le richieste ancora aperte dell'ospite e prepara un riepilogo breve. "
              + "Metti prima quella che scade prima.",
        What: new("Posso leggere prima la prenotazione, così so già le date.", "I can read the booking first, so I already know the dates."),
        Code: AgentReasons.AiAsksPerson,
        Hits: 3,
        Total: 5,
        Cases:
        [
            new("origine-sito-casazen", AgentCaseGroup.Interested, Before: false, After: true),
            new("crm-cliente-diretto", AgentCaseGroup.Interested, Before: false, After: true),
            new("checkin-atteso", AgentCaseGroup.Other, Before: true, After: true),
            new("crm-ritorno-in-arrivo", AgentCaseGroup.Other, Before: true, After: true),
        ],
        Scenario.AgentImprovement);

    /// <summary>It only reads, too. The AI always starts from the same two readings, and the code could do them: the tokens are of the showcase, no model was asked.</summary>
    public static DemoAgentLighterWorkTemplate AgentLighterWork { get; } = new(
        Key: "letture-prima-dell-ai",
        Flow: new(
            Key: "che-cosa-preparare",
            Name: "Che cosa preparare per l'arrivo (TEST)",
            Definition: new AgentFlowDefinition
            {
                Goal = new AgentFlowGoal { Text = "Sapere che cosa preparare in casa prima che arrivi l'ospite.", Checks = [AgentFlowPlanner.StepsCompletedCheck] },
                Steps =
                [
                    new AgentFlowStep
                    {
                        Key = "preparativi",
                        Kind = AgentStepKind.Agent,
                        AgentName = "Richieste degli ospiti",
                        Skills = [AgentSkillNames.GuestRequests],
                        Tools = ["bookings.get", "guests.requests"],
                        Name = new("Scrive che cosa preparare", "Writes what to prepare"),
                        Message = "Leggi la prenotazione e le richieste dell'ospite, poi scrivi in breve che cosa preparare in casa.",
                    },
                ],
                Loop = new AgentFlowLoop
                {
                    Kind = "delegated",
                    MaxAiDecisions = 6,
                    MaxRevisions = 1,
                    OnTransientError = AgentLoopRules.RetryOnce,
                    OnFailure = AgentLoopRules.HandOver,
                },
                Limits = new AgentFlowLimits { MaxSteps = 6 },
                Ask = [AgentReasons.ToolAmountOverLimit],
            },
            Scenario.AgentLighterWork),
        StepKey: "preparativi",
        Readings: ["bookings.get", "guests.requests"],
        TokensBefore: 5_400,
        TokensAfter: 2_100,
        Cases: ["origine-sito-casazen", "crm-cliente-diretto", "checkin-atteso", "crm-ritorno-in-arrivo"],
        Scenario.AgentLighterWork);

    /// <summary>Nothing to write: no assistant of another company may connect until an administrator says yes, and a reset leaves that choice as it is.</summary>
    public static DemoAgentOutsideAccessTemplate AgentOutsideAccess { get; } = new(Allowed: false, Scenario.AgentOutsideAccess);

    public static IReadOnlyList<string> AgentScenarios { get; } =
    [
        AgentRoutineFlow.Scenario, AgentCleaningFlow.Scenario, AgentPayFlow.Scenario, AgentArrivalsFlow.Scenario, AgentWaitingRun.Scenario, Scenario.AgentUpdateNotice,
        .. AgentMemories.Select(memory => memory.Scenario).Distinct(StringComparer.Ordinal), AgentBuilderAnswer.Scenario, AgentSuggestion.Scenario, AgentConnectedSite.Scenario,
        AgentStayOffer.Scenario, AgentImprovement.Scenario, AgentLighterWork.Scenario, AgentSolvedError.Scenario, AgentOutsideAccess.Scenario,
        AgentAnsweredGuest.Scenario, AgentFlowTodo.Scenario,
    ];
}

/// <param name="RoutineKey">The routine of the showcase the flow shows, and nothing else.</param>
public sealed record DemoAgentRoutineFlowTemplate(string RoutineKey, string Scenario);

public sealed record DemoAgentReadyFlowTemplate(string Key, string Name, string TemplateKey, decimal? MaxAmount, string Scenario);

/// <param name="Versions">The code of each version of the flow, from the first: the steps are the same.</param>
/// <param name="ActiveVersion">The version the flow works with. The ones after it wait for the person.</param>
public sealed record DemoAgentScriptFlowTemplate(
    string Key, string Name, string WebhookAddress, string ScriptStep, string ConfirmStep, AgentFlowDefinition Definition, IReadOnlyList<AgentScriptDraft> Versions, int ActiveVersion,
    string Scenario);

/// <param name="Days">How many days of arrivals of the showcase the run has read.</param>
public sealed record DemoAgentWaitingRunTemplate(string Key, string FlowKey, int Days, int StartedHoursAgo, string Scenario);

public sealed record DemoAgentNoticeTemplate(
    string FlowKey, AgentFlowNoticeStatus Status, int FromVersion, int ToVersion, int HoursAgo, IReadOnlyList<AgentNoticeItem> Items, string Scenario);

/// <param name="Text">What the host said; null for a habit CasaZen noticed and proposes.</param>
public sealed record DemoAgentMemoryTemplate(string Key, string PropertyKey, string? Text, string? CheckOutTime, int Cases, string Scenario);

public sealed record DemoAgentBuilderAnswerTemplate(string Key, IReadOnlyList<string> Functions, string Question, string Answer, string Scenario);

public sealed record DemoAgentSuggestionTemplate(string Key, AutomationPattern Pattern, string Scenario);

public sealed record DemoAgentSiteTemplate(string Key, string PortalKey, string Label, IReadOnlyList<string> Operations, string PropertyKey, string Scenario);

/// <param name="ArrivalDays">How many days later the guest would arrive.</param>
/// <param name="DepartureDays">How many days later the guest would leave.</param>
/// <param name="OpenDays">For how long the guest can answer: longer than a real offer, because the demo is shown for days after the reset.</param>
public sealed record DemoAgentStayOfferTemplate(string Key, string BookingKey, int ArrivalDays, int DepartureDays, int OpenDays, string Scenario);

/// <param name="Flow">The ready flow the answer comes from.</param>
/// <param name="Asked">What the guest wrote (it says TEST).</param>
/// <param name="AskedMinutesBefore">How long before the offer the guest wrote.</param>
public sealed record DemoAgentAnsweredGuestTemplate(string Key, DemoAgentReadyFlowTemplate Flow, string Asked, int AskedMinutesBefore, string Scenario);

/// <param name="RoutineKey">The routine of the showcase the flow holds: its «To do» is the one shown.</param>
/// <param name="BookingKey">The stay the flow worked on.</param>
/// <param name="ConfirmStep">The step the person added after the routine.</param>
/// <param name="Question">What that step asks.</param>
/// <param name="Reason">Why the person changed the flow, as its history says.</param>
/// <param name="MinutesAgo">How long before the reset the flow started on the stay.</param>
public sealed record DemoAgentFlowTodoTemplate(
    string Key, string RoutineKey, string BookingKey, string ConfirmStep, string Question, string Reason, int MinutesAgo, string Scenario);

public sealed record DemoAgentImprovedFlowTemplate(string Key, string Name, AgentFlowDefinition Definition, string Scenario);

/// <param name="FirstTask">What the step was asked to do in the first version of the flow.</param>
public sealed record DemoAgentSolvedErrorTemplate(string Key, string FlowKey, string StepKey, string FirstTask, AgentFlowText What, string Scenario);

/// <param name="Task">What the step would be asked to do instead.</param>
/// <param name="Code">How the cases that went wrong ended.</param>
public sealed record DemoAgentImprovementTemplate(
    string Key, string FlowKey, string StepKey, string Task, AgentFlowText What, string Code, int Hits, int Total, IReadOnlyList<DemoAgentImprovementCase> Cases, string Scenario);

public sealed record DemoAgentImprovementCase(string BookingKey, AgentCaseGroup Group, bool Before, bool After);

/// <param name="Readings">What the code would read before asking the AI.</param>
/// <param name="Cases">The stays the work was learned from.</param>
public sealed record DemoAgentLighterWorkTemplate(
    string Key, DemoAgentImprovedFlowTemplate Flow, string StepKey, IReadOnlyList<string> Readings, int TokensBefore, int TokensAfter, IReadOnlyList<string> Cases, string Scenario)
{
    public AgentStepWay WayFor(string fit) => new()
    {
        Fit = fit,
        Moves = [.. Readings.Select(tool => new AgentWayMove(tool, AgentJson.ToElement(new { bookingId = new Dictionary<string, object> { [AgentWayPlaces.From] = new[] { "/given/case/bookingId" } } }), true, []))],
    };
}

public sealed record DemoAgentOutsideAccessTemplate(bool Allowed, string Scenario);
