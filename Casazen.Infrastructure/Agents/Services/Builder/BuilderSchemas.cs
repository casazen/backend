using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>One kind of answer of the model: what it looks like, how long it may be and how clever the model has to be to give it.</summary>
/// <param name="Stage">Its name in the log.</param>
/// <param name="MostTokens">Its highest length, where it is lower than the one of the settings. It leaves room for a model that writes something before the answer.</param>
internal sealed record BuilderShape(string Stage, string Schema, AiModelTier Tier, int MostTokens = int.MaxValue)
{
    /// <summary>What the model reads: the schema itself only checks what it wrote.</summary>
    public string Outline { get; } = AgentJsonSchema.Parse(Schema).Outline();
}

/// <summary>Long texts, lists of too many things and names that do not exist are not limits of these schemas: the code cuts them, or says what is wrong.</summary>
internal static class BuilderSchemas
{
    private const string Names = """{ "type": "array", "items": { "type": "string" } }""";

    private const string Question =
        """
        { "type": "object", "properties": {
            "text": { "type": "string" },
            "kind": { "type": "string", "enum": ["choice", "text", "amount", "date", "house", "supplier", "colleague", "guest", "owner", "booking", "file"] },
            "options": { "type": "array", "items": { "type": "object", "properties": { "label": { "type": "string" }, "detail": { "type": "string" } }, "required": ["label"] } } },
          "required": ["text", "kind"] }
        """;

    private const string Lack =
        """
        { "type": "object", "properties": { "title": { "type": "string" }, "why": { "type": "string" }, "nearest": { "type": "string" }, "function": { "type": "string" } }, "required": ["why"] }
        """;

    private const string Page =
        """
        { "type": "object", "properties": { "key": { "type": "string" },
            "filters": { "type": "array", "items": { "type": "object", "properties": { "name": { "type": "string" }, "value": { "type": "string" } }, "required": ["name", "value"] } } },
          "required": ["key"] }
        """;

    public static BuilderShape Understanding { get; } = new(
        "understand",
        $$"""
        { "type": "object", "properties": {
            "intent": { "type": "string", "enum": ["automation", "change", "action", "page", "remember", "unsupported", "unclear"] },
            "wish": { "type": "string" },
            "names": { "type": "array", "items": { "type": "object", "properties": {
                "kind": { "type": "string", "enum": ["house", "supplier", "colleague", "guest", "owner", "booking"] }, "text": { "type": "string" } }, "required": ["kind", "text"] } },
            "flows": {{Names}},
            "starts": {{Names}},
            "functions": {{Names}},
            "once": { "type": "boolean" },
            "routine": { "type": "boolean" },
            "ready": { "type": "string" },
            "exact": { "type": "boolean" },
            "page": {{Page}},
            "reply": { "type": "string" },
            "memory": { "type": "string" },
            "question": {{Question}},
            "lacking": {{Lack}} },
          "required": ["intent"] }
        """,
        AiModelTier.Economy,
        MostTokens: 1_500);

    // The part of a routine has the members RoutineProposalPrompt reads: it is what says what is right in it.
    public static BuilderShape Plan { get; } = new(
        "compose",
        $$"""
        { "type": "object", "properties": {
            "relation": { "type": "string", "enum": ["none", "covers", "change", "conflict"] },
            "flow": { "type": "string" },
            "before": { "type": "string" },
            "after": { "type": "string" },
            "question": {{Question}},
            "cannot": {{Lack}},
            "ready": { "type": "string" },
            "name": { "type": "string" },
            "goal": { "type": "string" },
            "words": { "type": "string" },
            "houses": {{Names}},
            "maxAmount": { "type": "number", "minimum": 0 },
            "starts": { "type": "array", "items": { "type": "object", "properties": {
                "kind": { "type": "string", "enum": ["event", "schedule", "request", "webhook"] },
                "event": { "type": "string" }, "offsetHours": { "type": "integer" }, "days": { "type": "array", "items": { "type": "integer" } }, "time": { "type": "string" }, "fields": {{Names}} },
              "required": ["kind"] } },
            "checks": {{Names}},
            "ask": {{Names}},
            "deadline": { "type": "object", "properties": {
                "before": { "type": "string", "enum": ["nextArrival", "checkIn", "checkOut"] }, "minutes": { "type": "integer" } }, "required": ["before", "minutes"] },
            "steps": { "type": "array", "items": { "type": "object", "properties": {
                "key": { "type": "string" },
                "keep": { "type": "boolean" },
                "kind": { "type": "string", "enum": ["routine", "script", "webhook", "agent", "check", "confirm", "builtin", "browser"] },
                "title": { "type": "string" },
                "agentName": { "type": "string" },
                "why": { "type": "string" },
                "after": {{Names}},
                "when": { "type": "string" },
                "tools": {{Names}},
                "skills": {{Names}},
                "checks": {{Names}},
                "input": {{Names}},
                "message": { "type": "string" },
                "target": { "type": "string" },
                "spends": { "type": "boolean" },
                "code": { "type": "string" },
                "explanation": { "type": "string" },
                "existingRoutine": { "type": "string" },
                "routine": { "type": "object", "properties": {
                    "name": { "type": "string" }, "summary": { "type": "string" }, "event": { "type": "string" }, "days": { "type": "integer" }, "hours": { "type": "integer" },
                    "channels": {{Names}},
                    "minNights": { "type": "integer" }, "maxNights": { "type": "integer" }, "minGuests": { "type": "integer" }, "maxGuests": { "type": "integer" },
                    "actions": { "type": "array", "items": { "type": "object", "properties": {
                        "type": { "type": "string" }, "body": { "type": "string" }, "language": { "type": "string" }, "text": { "type": "string" },
                        "dueInDays": { "type": "integer" }, "days": { "type": "integer" }, "hours": { "type": "integer" }, "tag": { "type": "string" }, "kinds": {{Names}},
                        "maxExtraNights": { "type": "integer" }, "maxPriceDrop": { "type": "number" } }, "required": ["type"] } },
                    "notCovered": { "type": "string" } },
                  "required": ["name", "summary", "event", "actions"] },
                "onReject": { "type": "object", "properties": { "to": { "type": "string" }, "max": { "type": "integer" } }, "required": ["to", "max"] } },
              "required": ["key"] } } } }
        """,
        AiModelTier.Standard);

    public static BuilderShape Action { get; } = new(
        "act",
        $$"""
        { "type": "object", "properties": {
            "status": { "type": "string", "enum": ["done", "ask", "page", "cannot", "need", "other"] },
            "text": { "type": "string" },
            "question": {{Question}},
            "page": {{Page}},
            "lacking": {{Lack}},
            "functions": {{Names}} },
          "required": ["status"] }
        """,
        AiModelTier.Standard,
        MostTokens: 2_000);

    public const string File =
        """
        { "type": "object", "properties": {
            "about": { "type": "string", "maxLength": 200 },
            "values": { "type": "array", "maxItems": 40, "items": { "type": "object", "properties": {
                "name": { "type": "string", "maxLength": 80 }, "value": { "type": "string", "maxLength": 300 } },
              "required": ["name", "value"], "additionalProperties": false } } },
          "required": ["about", "values"], "additionalProperties": false }
        """;
}
