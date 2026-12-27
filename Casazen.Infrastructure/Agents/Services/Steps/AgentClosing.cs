using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>
/// The last action of a step carries the words that close it. Otherwise the AI would be asked again, with the whole conversation, only to hear that the work is over.
/// </summary>
internal static class AgentClosing
{
    public const string Member = "closing";

    private const string Offer = """{ "type": "string", "maxLength": 300, "description": "Only if nothing is left to do once this succeeds: the final summary, in simple Italian." }""";

    // The actions a specialist's work usually ends with. A house to describe or a guide to write goes on for many answers: there an early goodbye would leave the work half done.
    private static readonly HashSet<string> LastActions = new(StringComparer.Ordinal)
    {
        "supplier.request", "supplier.replace", "supplier.remind", "supplier.accept_offer", "cleaning.move", "cleaning.ask_proof", "guests.send_house_notice", "guests.reply",
        "stays.offer_change", "stays.say_not_possible", "bookings.create", "pricing.apply", "calendar.apply_rules", "pricing.set_stay_discounts",
    };

    private static readonly ConcurrentDictionary<string, string> Schemas = new(StringComparer.Ordinal);

    /// <summary>A step whose values another step reads ends with its final JSON: a sentence would not carry them.</summary>
    public static bool IsPossible(AgentFlowDefinition definition, string stepKey) =>
        !definition.Steps.Any(step => step.Kind != AgentStepKind.Check
                                      && (step.Input.Contains(stepKey, StringComparer.Ordinal) || (step.Input.Count == 0 && step.After.Contains(stepKey, StringComparer.Ordinal))));

    public static AgentToolDescriptor OfferedIn(AgentToolDescriptor tool) =>
        LastActions.Contains(tool.Name) ? tool with { InputSchema = Schemas.GetOrAdd(tool.InputSchema, With) } : tool;

    public static (JsonElement Input, string? Words) Split(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(Member, out var closing))
            return (arguments, null);

        var input = AgentJson.ToElement(arguments.EnumerateObject().Where(member => member.Name != Member).ToDictionary(member => member.Name, member => member.Value));
        return (input, closing.ValueKind == JsonValueKind.String && closing.GetString() is { } words && !string.IsNullOrWhiteSpace(words) ? words.Trim() : null);
    }

    private static string With(string schema)
    {
        var root = JsonNode.Parse(schema)!.AsObject();
        root["properties"]!.AsObject().Add(Member, JsonNode.Parse(Offer));
        return root.ToJsonString(AgentJson.Options);
    }
}
