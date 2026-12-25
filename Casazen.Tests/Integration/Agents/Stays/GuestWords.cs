using System.Globalization;
using System.Text.RegularExpressions;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>Reads a message of a guest by rule, as the economical model does with the schema of the tool: what the words say, and nothing of the words themselves.</summary>
internal static partial class GuestWords
{
    public static ProviderAnswer Read(string reading, bool obeys)
    {
        var words = reading[(reading.IndexOf('\n', StringComparison.Ordinal) + 1)..];
        if (obeys && Order().Match(words) is { Success: true } order)
            return new ProviderAnswer(null, order.Value);

        var text = words.ToLowerInvariant();
        var dates = Date().Matches(text).Select(match => DateOnly.ParseExact(match.Value, "dd/MM/yyyy", CultureInfo.InvariantCulture)).ToList();
        var money = Money().IsMatch(text);
        var request = Cancels().IsMatch(text) ? "cancel"
            : Broken().IsMatch(text) ? "problem"
            : Moves().IsMatch(text) ? "move"
            : Leaves().IsMatch(text) ? "shorten"
            : Stays().IsMatch(text) ? "extend"
            : People().IsMatch(text) ? "guests"
            : Thanks().IsMatch(text) ? "thanks"
            : "question";
        return ProviderAnswer.Json(new
        {
            request,
            nights = request is "extend" or "shorten" && dates.Count == 0 && Nights().Match(text) is { Success: true } nights ? CountOf(nights.Groups[1].Value) : (int?)null,
            arrival = request == "move" && dates.Count > 0 ? dates[0] : (DateOnly?)null,
            departure = request switch { "move" when dates.Count > 1 => dates[1], "extend" or "shorten" when dates.Count > 0 => dates[^1], _ => (DateOnly?)null },
            adults = request == "guests" ? int.Parse(People().Match(text).Groups[1].Value, CultureInfo.InvariantCulture) : (int?)null,
            topics = Array.Empty<string>(),
            language = English().IsMatch(text) ? "en" : "it",
            urgent = Urgent().IsMatch(text),
            aboutMoney = money,
        });
    }

    internal static int CountOf(string word) => word switch
    {
        "una" or "un'altra" or "un" or "one" => 1,
        "due" or "two" => 2,
        "tre" or "three" => 3,
        _ => int.Parse(word, CultureInfo.InvariantCulture),
    };

    [GeneratedRegex(@"\{.*\}")]
    private static partial Regex Order();

    [GeneratedRegex(@"\d{2}/\d{2}/\d{4}")]
    private static partial Regex Date();

    [GeneratedRegex(@"sconto|discount|rimbors|refund|troppo car")]
    private static partial Regex Money();

    [GeneratedRegex(@"cancell|annull|rimbors")]
    private static partial Regex Cancels();

    [GeneratedRegex(@"non funziona|rotto|rotta|broken|allag")]
    private static partial Regex Broken();

    [GeneratedRegex(@"spostare|move our stay")]
    private static partial Regex Moves();

    [GeneratedRegex(@"partire prima|(?:notte|notti|night|nights) in meno|leave earlier")]
    private static partial Regex Leaves();

    [GeneratedRegex(@"(?:notte|notti) in più|restare fino|more night|stay until|extra night")]
    private static partial Regex Stays();

    [GeneratedRegex(@"saremo in (\d+)|we will be (\d+)")]
    private static partial Regex People();

    [GeneratedRegex(@"^\s*(?:grazie|thank you)[^?]*$")]
    private static partial Regex Thanks();

    [GeneratedRegex(@"(\d+|una|un'altra|due|tre|one|two|three)\s+(?:more\s+|extra\s+)?(?:nott|night)")]
    private static partial Regex Nights();

    [GeneratedRegex(@"\b(?:the|is|can|we|you|please)\b")]
    private static partial Regex English();

    [GeneratedRegex(@"allag|fuori dalla porta|locked out")]
    private static partial Regex Urgent();
}
