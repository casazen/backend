using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Outside;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// What a function still needs from the person. A function that knows more, for example which choices there are, says it by itself; for every other one that answers with
/// <c>missing</c> the question is written from its input.
/// </summary>
public sealed class BuilderNeeds(IEnumerable<AgentTextSource> sources)
{
    private const string House = "propertyId";

    /// <returns><c>null</c> when nothing is missing, or when it is something only the AI can ask for.</returns>
    internal AgentToolNeed? Of(AgentToolDescriptor tool, AgentToolResult result)
    {
        if (tool.Effect != AgentToolEffect.Read && result.Outcome is AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation)
            return null;
        if (result.Need is { } need)
            return need;
        if (NextIn(result.Output) is not { } argument || Properties(tool) is not { } properties || !properties.TryGetProperty(argument, out var schema)
            || KindOf(argument, schema) is not { } kind || Word(argument) is not { } label)
        {
            return null;
        }

        var choices = kind == AgentToolNeedKind.Choice ? ChoicesOf(argument, schema) : [];
        return choices is null ? null : new AgentToolNeed(kind, argument, AgentBuilderTexts.Of("DataAsk", label)) { Choices = choices };
    }

    internal static JsonElement? Properties(AgentToolDescriptor tool) => AgentJsonSchema.Parse(tool.InputSchema).Root.TryGetProperty("properties", out var properties) ? properties : null;

    /// <summary>The function cannot be called without one of these values.</summary>
    internal static bool Requires(AgentToolDescriptor tool, params ReadOnlySpan<string> arguments)
    {
        if (!AgentJsonSchema.Parse(tool.InputSchema).Root.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var member in required.EnumerateArray())
        {
            if (member.ValueKind == JsonValueKind.String && arguments.Contains(member.GetString()))
                return true;
        }

        return false;
    }

    private static string? NextIn(JsonElement? output)
    {
        if (output is not { ValueKind: JsonValueKind.Object } answer || !answer.TryGetProperty("missing", out var missing))
            return null;

        IReadOnlyList<string> names = missing.ValueKind switch
        {
            JsonValueKind.String => [missing.GetString()!],
            JsonValueKind.Array => [.. missing.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!)],
            _ => [],
        };
        return answer.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String && names.Contains(next.GetString()) ? next.GetString() : names.FirstOrDefault();
    }

    private static AgentToolNeedKind? KindOf(string argument, JsonElement schema)
    {
        if (schema.TryGetProperty("enum", out _))
            return AgentToolNeedKind.Choice;

        var type = schema.TryGetProperty("type", out var written) && written.ValueKind == JsonValueKind.String ? written.GetString() : null;
        var format = schema.TryGetProperty("format", out var said) ? said.GetString() : null;
        return (type, format, AgentPromptPatterns.PlaceholderOfMember(argument)) switch
        {
            ("string", _, AgentPromptPatterns.Email) => AgentToolNeedKind.Email,
            ("string", _, AgentPromptPatterns.Phone) => AgentToolNeedKind.Phone,
            (_, _, not null) => null,
            ("string", "date", _) => AgentToolNeedKind.Day,
            ("string", "uuid", _) => argument == House ? AgentToolNeedKind.House : null,
            ("string", null, _) => AgentToolNeedKind.Text,
            ("integer", _, _) => AgentToolNeedKind.Number,
            ("number", _, _) => AgentToolNeedKind.Amount,
            _ => null,
        };
    }

    // A value without a name for people cannot be shown to them.
    private List<AgentToolNeedChoice>? ChoicesOf(string argument, JsonElement schema)
    {
        var values = schema.GetProperty("enum").EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToList();
        var labels = values.Select(value => Word(argument, value)).OfType<string>().ToList();
        return values.Count > 0 && labels.Count == values.Count
            ? [.. values.Zip(labels, (value, label) => new AgentToolNeedChoice(label, AgentJson.ToElement(new Dictionary<string, string>(StringComparer.Ordinal) { [argument] = value })))]
            : null;
    }

    private string? Word(string field, string? value = null) => sources.Select(source => source.Find(AgentOutsideWords.LabelKeyOf(field, value), CultureInfo.CurrentUICulture)).FirstOrDefault(text => text is not null);
}
