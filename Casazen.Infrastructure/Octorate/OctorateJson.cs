using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// Reads the members of an Octorate answer without regard to case and without ever throwing on a shape it does not know (E02/F02/US01):
/// a member that is missing, or of another kind, is <c>null</c>. The readers of the reservations and of the calendar are built on it. Nothing
/// here logs: the values are personal data or amounts.
/// </summary>
internal static partial class OctorateJson
{
    internal static JsonElement? Find(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var exact))
                return exact;
        }

        foreach (var property in element.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(name, property.Name, StringComparison.OrdinalIgnoreCase))
                    return property.Value;
            }
        }

        return null;
    }

    internal static string? Text(JsonElement element, params string[] names) =>
        Find(element, names) is { } value ? TextOf(value) : null;

    internal static string? TextOf(JsonElement value)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    internal static int? Int(JsonElement element, params string[] names)
    {
        if (Find(element, names) is not { } value || !OctorateHttp.TryReadLong(value, out var number))
            return null;

        return number is >= int.MinValue and <= int.MaxValue ? (int)number : null;
    }

    /// <summary>An amount from a JSON number or a numeric string (invariant culture).</summary>
    internal static decimal? Decimal(JsonElement element, params string[] names)
    {
        if (Find(element, names) is not { } value)
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    internal static bool? Bool(JsonElement element, params string[] names)
    {
        if (Find(element, names) is not { } value)
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            JsonValueKind.Number when value.TryGetInt32(out var number) && number is 0 or 1 => number == 1,
            _ => null,
        };
    }

    internal static DateTime? Instant(JsonElement element, params string[] names)
    {
        if (Find(element, names) is not { } value)
            return null;

        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetInt64(out var epoch) ? FromUnixTime(epoch) : null;

        return InstantOf(TextOf(value));
    }

    /// <summary>
    /// An instant written as Unix time (seconds or milliseconds) or as an ISO date and time. Octorate writes its times as Java zoned times,
    /// <c>2027-11-14T23:00:00+00:00[UTC]</c>: the zone in brackets only names the offset already given, and .NET does not read it.
    /// </summary>
    internal static DateTime? InstantOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var value = text.Trim();
        if (value.Length >= 10 && value.All(char.IsAsciiDigit) && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return FromUnixTime(number);

        if (value.EndsWith(']') && value.IndexOf('[') is > 0 and var zone)
            value = value[..zone];

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;
    }

    /// <summary>The form of a value with its digits masked (<c>9999-99-99</c>): it tells a format Octorate wrote without telling the value.</summary>
    internal static string? ShapeOf(string? text) =>
        text is null ? null : MaskDigits().Replace(text.Length <= 48 ? text : text[..48], "9");

    internal static DateOnly? DateOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        return DatePrefix().IsMatch(trimmed)
               && DateOnly.TryParseExact(trimmed[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    private static DateTime? FromUnixTime(long value)
    {
        try
        {
            return (value > 99_999_999_999L ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value)).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex DatePrefix();

    [GeneratedRegex(@"\d", RegexOptions.CultureInvariant)]
    private static partial Regex MaskDigits();
}
