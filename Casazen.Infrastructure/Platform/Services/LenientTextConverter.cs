using System.Text.Json;
using System.Text.Json.Serialization;

namespace Casazen.Infrastructure.Services;

// Models asked for a text field sometimes answer with a list of paragraphs, a number or an object of parts: they are
// still the text the host asked for, so they are joined instead of failing the whole answer.
internal sealed class LenientTextConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return Text(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }

    private static string? Text(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.ToString(),
        JsonValueKind.Array => Join(element.EnumerateArray().Select(Text)),
        JsonValueKind.Object => Join(element.EnumerateObject().Select(property => Text(property.Value))),
        _ => null,
    };

    private static string? Join(IEnumerable<string?> parts)
    {
        var text = string.Join("\n\n", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        return text.Length == 0 ? null : text;
    }
}
