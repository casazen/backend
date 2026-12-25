using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

/// <summary>What a flow relies on when it uses a tool. If any of it changes, the flows written before no longer say what they do: it takes a new version of the tool.</summary>
public static class AgentToolContract
{
    public static string FingerprintOf(AgentToolDescriptor tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        using var schema = JsonDocument.Parse(tool.InputSchema);
        return AgentJson.Fingerprint(
            tool.Name,
            AgentJson.ToElement(new { effect = tool.Effect, permission = tool.Permission, featureFlag = tool.FeatureFlag ?? string.Empty, confirmation = tool.Confirmation, input = Shape(schema.RootElement) }));
    }

    // The explanations inside the schema help the AI and may be written better at any time: they change no call.
    private static object? Shape(JsonElement schema) => schema.ValueKind switch
    {
        JsonValueKind.Object => schema.EnumerateObject()
            .Where(member => member.Name != "description" || member.Value.ValueKind != JsonValueKind.String)
            .ToDictionary(member => member.Name, member => Shape(member.Value), StringComparer.Ordinal),
        JsonValueKind.Array => schema.EnumerateArray().Select(Shape).ToList(),
        _ => schema.Clone(),
    };
}
