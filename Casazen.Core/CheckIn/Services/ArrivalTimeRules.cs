using System.Globalization;

namespace Casazen.Core.Services;

// Validate only the format here. The stay lifecycle checks the local time when registering arrival.
public static class ArrivalTimeRules
{
    public const string Late = "late";

    public const int MaxLength = 5;

    public static bool TryNormalize(string? value, out string? normalized)
    {
        normalized = null;
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return true;

        if (string.Equals(text, Late, StringComparison.OrdinalIgnoreCase))
        {
            normalized = Late;
            return true;
        }

        var parts = text.Split(':');
        if (parts.Length == 2
            && parts[0].Length is >= 1 and <= 2
            && parts[1].Length == 2
            && parts.All(part => part.All(char.IsAsciiDigit))
            && int.Parse(parts[0], CultureInfo.InvariantCulture) is var hour and <= 23
            && int.Parse(parts[1], CultureInfo.InvariantCulture) is var minute and <= 59)
        {
            normalized = string.Create(CultureInfo.InvariantCulture, $"{hour:00}:{minute:00}");
            return true;
        }

        return false;
    }
}
