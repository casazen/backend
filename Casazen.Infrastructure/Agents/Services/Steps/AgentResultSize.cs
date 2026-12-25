using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>Brings the result of a tool within a size by leaving out the end of its longest lists, and says how many it left out: what remains is still whole and valid.</summary>
internal static class AgentResultSize
{
    private const string LeftOut = "LeftOut";

    public static JsonElement Fit(JsonElement value, int maxLength)
    {
        if (value.GetRawText().Length <= maxLength)
            return value;

        var root = JsonNode.Parse(value.GetRawText())!;
        while (Written(root).Length > maxLength)
        {
            if (Longest(root) is not { Count: > 1 } list)
                return AgentJson.ToElement(new { cut = true, text = Written(root)[..maxLength] });
            Halve(list);
        }

        return JsonSerializer.SerializeToElement(root, AgentJson.Options);
    }

    private static string Written(JsonNode node) => node.ToJsonString(AgentJson.Options);

    private static void Halve(JsonArray list)
    {
        var kept = list.Count / 2;
        var removed = list.Count - kept;
        list.RemoveRange(kept, removed);
        if (list.Parent is not JsonObject owner)
            return;

        var name = $"{list.GetPropertyName()}{LeftOut}";
        owner[name] = removed + (owner[name]?.GetValue<int>() ?? 0);
    }

    private static JsonArray? Longest(JsonNode node) => Lists(node).Where(list => list.Count > 1).MaxBy(list => Written(list).Length);

    private static IEnumerable<JsonArray> Lists(JsonNode? node) => node switch
    {
        JsonArray list => list.SelectMany(Lists).Prepend(list),
        JsonObject map => map.SelectMany(member => Lists(member.Value)),
        _ => [],
    };
}
