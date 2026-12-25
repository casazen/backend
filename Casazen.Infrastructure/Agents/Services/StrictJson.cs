using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Casazen.Infrastructure.Agents.Services;

internal static class StrictJson
{
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    /// <summary>Reads a JSON text written by a model or by a stranger. A string with half a character parses but cannot be read, so it is refused here and not later.</summary>
    public static bool TryRead(string text, [NotNullWhen(true)] out JsonElement? value)
    {
        value = null;
        try
        {
            using var document = JsonDocument.Parse(text, Strict);
            ReadStrings(document.RootElement);
            value = document.RootElement.Clone();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void ReadStrings(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                _ = value.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    ReadStrings(item);
                break;
            case JsonValueKind.Object:
                foreach (var member in value.EnumerateObject())
                {
                    _ = member.Name;
                    ReadStrings(member.Value);
                }

                break;
        }
    }
}
