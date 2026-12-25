using System.Text.Json;
using Casazen.Core.Agents.Contracts;

namespace Casazen.Infrastructure.Agents.Services.Updates;

/// <summary>The words of the input of a function: the names of its members, and the values it takes when nobody chooses.</summary>
internal static class AgentSchemaWords
{
    public static IReadOnlySet<string> Defaults(IEnumerable<AgentToolDescriptor> tools)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        Walk(tools, (name, value) =>
        {
            if (name is "default" or "const")
                found.Add(TextOf(value));
            else if (name == "enum" && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1)
                found.Add(TextOf(value[0]));
        });
        return found;
    }

    public static IReadOnlySet<string> Members(IEnumerable<AgentToolDescriptor> tools)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        Walk(tools, (name, value) =>
        {
            if (name == "properties" && value.ValueKind == JsonValueKind.Object)
                found.UnionWith(value.EnumerateObject().Select(member => member.Name));
        });
        return found;
    }

    private static void Walk(IEnumerable<AgentToolDescriptor> tools, Action<string, JsonElement> read)
    {
        foreach (var tool in tools)
        {
            using var schema = JsonDocument.Parse(tool.InputSchema);
            Walk(schema.RootElement, read);
        }
    }

    private static void Walk(JsonElement value, Action<string, JsonElement> read)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                Walk(item, read);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var member in value.EnumerateObject())
            {
                read(member.Name, member.Value);
                Walk(member.Value, read);
            }
        }
    }

    private static string TextOf(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
}
