using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Models;

namespace Casazen.Tests.Unit.Agents;

internal static class AgentFlowSamples
{
    public static AgentFlowVocabulary Vocabulary { get; } = new(
        Tools: ["cleaning.find_window", "cleaning.propose_slot", "supplier.request", "evidence.check_photos", "messages.draft"],
        Checks: ["cleaning.completed", "evidence.complete", "booking.active"],
        Skills: ["cleaning-turnover"],
        Events: ["checkoutOccurred", "beforeCheckin"],
        EventsWithOffset: ["beforeCheckin"]);

    public const string Cleaning = """
        {
          "schema": 2,
          "goal": { "text": "Ogni casa pulita prima dell'arrivo", "checks": ["cleaning.completed"], "deadline": { "before": "nextArrival", "minutes": 120 } },
          "triggers": [{ "kind": "event", "event": "checkoutOccurred" }],
          "steps": [
            { "key": "pulizie", "kind": "agent", "skills": ["cleaning-turnover"], "tools": ["cleaning.find_window", "supplier.request"],
              "name": { "it": "Trova chi pulisce", "en": "Find a cleaner" }, "agentName": "Pulizie" },
            { "key": "controllo", "kind": "check", "after": ["pulizie"], "input": ["evidence.complete"], "onReject": { "to": "pulizie", "max": 1 } },
            { "key": "avviso", "kind": "confirm", "after": ["controllo"], "when": "deadline.at_risk", "message": "La casa non sarà pronta: avviso l'ospite?" }
          ],
          "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "nextSupplier" },
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["amount.over_limit", "deadline.at_risk"]
        }
        """;

    public static AgentFlowDefinition Parse(string json) => AgentFlowDefinition.Parse(JsonDocument.Parse(json).RootElement);
}
