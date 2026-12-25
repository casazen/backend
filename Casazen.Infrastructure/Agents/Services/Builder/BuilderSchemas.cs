namespace Casazen.Infrastructure.Agents.Services.Builder;

internal static class BuilderSchemas
{
    private const string Question =
        """
        { "type": ["object", "null"], "properties": {
            "text": { "type": "string", "minLength": 1, "maxLength": 200 },
            "kind": { "type": "string", "enum": ["choice", "text", "amount", "date", "house", "supplier", "colleague", "guest", "owner", "booking", "file"] },
            "options": { "type": "array", "maxItems": 5, "items": { "type": "object", "properties": {
                "label": { "type": "string", "minLength": 1, "maxLength": 80 }, "detail": { "type": ["string", "null"], "maxLength": 160 } },
              "required": ["label"], "additionalProperties": false } } },
          "required": ["text", "kind"], "additionalProperties": false }
        """;

    private const string Lack =
        """
        { "type": ["object", "null"], "properties": {
            "title": { "type": ["string", "null"], "maxLength": 80 },
            "why": { "type": "string", "minLength": 1, "maxLength": 300 },
            "nearest": { "type": ["string", "null"], "maxLength": 200 },
            "function": { "type": ["string", "null"], "maxLength": 80 } },
          "required": ["why"], "additionalProperties": false }
        """;

    private const string Page =
        """
        { "type": ["object", "null"], "properties": {
            "key": { "type": "string", "maxLength": 60 },
            "filters": { "type": ["array", "null"], "maxItems": 8, "items": { "type": "object", "properties": {
                "name": { "type": "string", "maxLength": 40 }, "value": { "type": "string", "maxLength": 120 } },
              "required": ["name", "value"], "additionalProperties": false } } },
          "required": ["key"], "additionalProperties": false }
        """;

    private const string Names = """{ "type": ["array", "null"], "maxItems": 12, "items": { "type": "string", "maxLength": 80 } }""";

    public static string Understanding { get; } =
        $$"""
        { "type": "object", "properties": {
            "intent": { "type": "string", "enum": ["automation", "change", "action", "page", "remember", "unsupported", "unclear"] },
            "wish": { "type": "string", "maxLength": 1000 },
            "reply": { "type": "string", "maxLength": 300 },
            "names": { "type": "array", "maxItems": 10, "items": { "type": "object", "properties": {
                "kind": { "type": "string", "enum": ["house", "supplier", "colleague", "guest", "owner", "booking"] }, "text": { "type": "string", "minLength": 1, "maxLength": 120 } },
              "required": ["kind", "text"], "additionalProperties": false } },
            "flows": { "type": "array", "maxItems": 3, "items": { "type": "string", "maxLength": 20 } },
            "starts": { "type": "array", "maxItems": 5, "items": { "type": "string", "maxLength": 60 } },
            "functions": { "type": "array", "maxItems": 12, "items": { "type": "string", "maxLength": 80 } },
            "page": {{Page}},
            "memory": { "type": ["string", "null"], "maxLength": 300 },
            "question": {{Question}},
            "lacking": {{Lack}} },
          "required": ["intent", "wish", "reply"], "additionalProperties": false }
        """;

    // The part of a routine has the members RoutineProposalPrompt reads: it is what says what is right in it.
    public static string Plan { get; } =
        $$"""
        { "type": "object", "properties": {
            "relation": { "type": "string", "enum": ["none", "covers", "change", "conflict"] },
            "flow": { "type": ["string", "null"], "maxLength": 20 },
            "before": { "type": ["string", "null"], "maxLength": 300 },
            "after": { "type": ["string", "null"], "maxLength": 300 },
            "question": {{Question}},
            "cannot": {{Lack}},
            "ready": { "type": ["string", "null"], "maxLength": 80 },
            "name": { "type": ["string", "null"], "maxLength": 80 },
            "goal": { "type": ["string", "null"], "maxLength": 300 },
            "words": { "type": ["string", "null"], "maxLength": 500 },
            "houses": {{Names}},
            "maxAmount": { "type": ["number", "null"], "minimum": 0 },
            "starts": { "type": ["array", "null"], "maxItems": 5, "items": { "type": "object", "properties": {
                "kind": { "type": "string", "enum": ["event", "schedule", "request", "webhook"] },
                "event": { "type": ["string", "null"], "maxLength": 60 },
                "offsetHours": { "type": ["integer", "null"], "minimum": 0 },
                "days": { "type": ["array", "null"], "maxItems": 7, "items": { "type": "integer", "minimum": 1, "maximum": 7 } },
                "time": { "type": ["string", "null"], "maxLength": 5 },
                "fields": { "type": ["array", "null"], "maxItems": 20, "items": { "type": "string", "maxLength": 60 } } },
              "required": ["kind"], "additionalProperties": false } },
            "checks": {{Names}},
            "ask": {{Names}},
            "deadline": { "type": ["object", "null"], "properties": {
                "before": { "type": "string", "enum": ["nextArrival", "checkIn", "checkOut"] }, "minutes": { "type": "integer", "minimum": 0 } },
              "required": ["before", "minutes"], "additionalProperties": false },
            "steps": { "type": ["array", "null"], "maxItems": 20, "items": { "type": "object", "properties": {
                "key": { "type": "string", "minLength": 1, "maxLength": 60 },
                "keep": { "type": ["boolean", "null"] },
                "kind": { "type": ["string", "null"], "enum": ["routine", "script", "webhook", "agent", "check", "confirm", "builtin", "browser", null] },
                "titleIt": { "type": ["string", "null"], "maxLength": 80 },
                "titleEn": { "type": ["string", "null"], "maxLength": 80 },
                "agentName": { "type": ["string", "null"], "maxLength": 40 },
                "why": { "type": ["string", "null"], "maxLength": 300 },
                "after": {{Names}},
                "when": { "type": ["string", "null"], "maxLength": 120 },
                "tools": {{Names}},
                "skills": {{Names}},
                "checks": {{Names}},
                "input": {{Names}},
                "message": { "type": ["string", "null"], "maxLength": 500 },
                "target": { "type": ["string", "null"], "maxLength": 120 },
                "spends": { "type": ["boolean", "null"] },
                "code": { "type": ["string", "null"], "maxLength": 12000 },
                "explanation": { "type": ["string", "null"], "maxLength": 400 },
                "existingRoutine": { "type": ["string", "null"], "maxLength": 20 },
                "routine": { "type": ["object", "null"], "properties": {
                    "name": { "type": "string" }, "summary": { "type": "string" }, "event": { "type": "string" },
                    "days": { "type": ["integer", "null"] }, "hours": { "type": ["integer", "null"] },
                    "channels": { "type": ["array", "null"], "items": { "type": "string" } },
                    "minNights": { "type": ["integer", "null"] }, "maxNights": { "type": ["integer", "null"] },
                    "minGuests": { "type": ["integer", "null"] }, "maxGuests": { "type": ["integer", "null"] },
                    "actions": { "type": "array", "items": { "type": "object", "properties": {
                        "type": { "type": "string" }, "body": { "type": ["string", "null"] }, "language": { "type": ["string", "null"] }, "text": { "type": ["string", "null"] },
                        "dueInDays": { "type": ["integer", "null"] }, "days": { "type": ["integer", "null"] }, "hours": { "type": ["integer", "null"] },
                        "tag": { "type": ["string", "null"] }, "kinds": { "type": ["array", "null"], "items": { "type": "string" } },
                        "maxExtraNights": { "type": ["integer", "null"] }, "maxPriceDrop": { "type": ["number", "null"] } },
                      "required": ["type"], "additionalProperties": false } },
                    "notCovered": { "type": ["string", "null"] } },
                  "required": ["name", "summary", "event", "actions"], "additionalProperties": false },
                "onReject": { "type": ["object", "null"], "properties": { "to": { "type": "string" }, "max": { "type": "integer", "minimum": 1, "maximum": 3 } },
                  "required": ["to", "max"], "additionalProperties": false } },
              "required": ["key"], "additionalProperties": false } } },
          "required": ["relation"], "additionalProperties": false }
        """;

    public static string Action { get; } =
        $$"""
        { "type": "object", "properties": {
            "status": { "type": "string", "enum": ["done", "ask", "page", "cannot"] },
            "text": { "type": "string", "maxLength": 1500 },
            "question": {{Question}},
            "page": {{Page}},
            "lacking": {{Lack}} },
          "required": ["status", "text"], "additionalProperties": false }
        """;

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
