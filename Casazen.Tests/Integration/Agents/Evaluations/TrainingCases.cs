using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Evaluations;

/// <summary>Requests of the training with what an AI that is right answers to each of them.</summary>
internal static class TrainingCases
{
    public const string Reminder = "Se la sera Pulizie Splendor non mi ha ancora detto se viene, mandagli un promemoria";

    public static KnowledgeCase Remind { get; } = new()
    {
        Id = "prova-promemoria",
        Family = "fornitori.silenzio",
        Split = KnowledgeCase.Train,
        Text = Reminder,
        Outcome = AgentRequestOutcomes.Proposal,
        Uses = ["supplier.remind"],
        Start = KnowledgeThen.Schedule,
        Card = "fornitori.silenzio",
        Kind = KnowledgeKinds.Clear,
        Skills = [KnowledgeSkills.Domain, KnowledgeSkills.Economy],
        Then = new KnowledgeThen(KnowledgeThen.Schedule, KnowledgeThen.Yes, ["supplier.remind"], ["supplier.request"], KnowledgeThen.Done),
    };

    public static JsonElement[] RemindAnswers => [Understood("automation", "Sollecitare la sera chi pulisce e non risponde", ready: "silent-suppliers", exact: true)];

    /// <summary>One that is asked when, and that asks for a yes every time it works.</summary>
    public static KnowledgeCase Beds { get; } = new()
    {
        Id = "prova-letti",
        Family = "soggiorni.letti",
        Split = KnowledgeCase.Train,
        Text = "Ogni venerdì conta i letti da preparare e chiedimi se va bene",
        Outcome = AgentRequestOutcomes.Proposal,
        Uses = ["bookings.arrivals"],
        Start = KnowledgeThen.Schedule,
        Kind = KnowledgeKinds.Conditions,
        Skills = [KnowledgeSkills.Architecture],
        Business = KnowledgeBusinesses.HostBase,
        Answers = [new KnowledgeAnswer(KnowledgeAnswer.When, "Alle 9")],
        Then = new KnowledgeThen(KnowledgeThen.Schedule, KnowledgeThen.Yes, ["bookings.arrivals"], ["supplier.request"], KnowledgeThen.Done),
    };

    public static JsonElement[] BedsAnswers =>
    [
        Understood("automation", "Ogni venerdì contare i letti", starts: ["schedule"], functions: ["bookings.arrivals"]),
        Json(new { question = Ask("A che ora vuoi che lo faccia?", "choice", "Alle 9", "Alle 18") }),
        Understood("automation", "Ogni venerdì alle 9 contare i letti", starts: ["schedule"], functions: ["bookings.arrivals"]),
        Flow("Letti del venerdì", "Ogni venerdì alle 9 conta i letti da preparare e ti chiede se va bene.",
            [Script("conta", "Conta i letti da preparare.", CountBeds, ["bookings.arrivals"]), Confirm("si", "Va bene così?", ["conta"], "step.conta.ok")], [At("9:00", 5)]),
    ];

    public static EvaluationCase Of(KnowledgeCase known) => EvaluationCatalog.Of(
        new AgentEvaluationSelection(known.Split == KnowledgeCase.Exam ? AgentEvaluationSet.Exam : known.Split == KnowledgeCase.Control ? AgentEvaluationSet.Control : AgentEvaluationSet.Train), [known]).Single();
}
