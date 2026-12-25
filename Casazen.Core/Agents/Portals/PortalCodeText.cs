using System.Text.RegularExpressions;

namespace Casazen.Core.Agents.Portals;

/// <summary>Finds the code in a message of the site. Only the digits come out of here: the text of the message is somebody else's and goes nowhere.</summary>
public static partial class PortalCodeText
{
    private const int MaxLength = 20_000;

    private static readonly string[] Words = ["codice", "code", "otp", "pin", "token", "password temporanea", "verifica", "verification"];

    public static string? Find(string? message, int digits)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;

        var text = message.Length > MaxLength ? message[..MaxLength] : message;
        text = Spaces().Replace(Tags().Replace(Hidden().Replace(text, " "), " "), " ");
        var candidates = Regex.Matches(text, $@"(?<![\d.,/:€#-]){Group(digits)}(?![\d/:€%-]|[.,]\d)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            .Select(match => (Value: match.Value.Replace(" ", string.Empty, StringComparison.Ordinal), Distance: DistanceToWord(text, match.Index, match.Length)))
            .Where(candidate => candidate.Distance is not null)
            .OrderBy(candidate => candidate.Distance)
            .Select(candidate => candidate.Value)
            .Distinct()
            .ToList();
        return candidates.FirstOrDefault();
    }

    /// <summary>What a person typed: spaces and dashes are how the message shows it.</summary>
    public static string? Typed(string? text)
    {
        var code = text is null ? string.Empty : Separators().Replace(text, string.Empty);
        return Code().IsMatch(code) ? code : null;
    }

    private static string Group(int digits) => digits % 2 == 0 ? $@"\d{{{digits / 2}}} ?\d{{{digits / 2}}}" : $@"\d{{{digits}}}";

    // A date or a phone number has as many digits as a code: only the word next to it tells them apart.
    private static int? DistanceToWord(string text, int start, int length)
    {
        const int Reach = 120;
        var from = Math.Max(0, start - Reach);
        var around = text[from..Math.Min(text.Length, start + length + Reach)];
        var here = start - from;
        return Words
            .SelectMany(word => Regex.Matches(around, $@"\b{word}\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            .Select(match => (int?)Math.Abs(match.Index - here))
            .Min();
    }

    [GeneratedRegex(@"<(script|style)\b.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"<[^>]{1,2000}>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"(?:\s|&nbsp;)+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[\s\-.]+", RegexOptions.CultureInvariant)]
    private static partial Regex Separators();

    [GeneratedRegex(@"^[A-Za-z0-9]{4,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Code();
}
