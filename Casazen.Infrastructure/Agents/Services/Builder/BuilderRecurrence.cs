using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Whether somebody asks for something to be done every time. The words are enough, and a model that takes it for a job of now does it once and forgets it.</summary>
internal static partial class BuilderRecurrence
{
    public static bool IsAskedFor(string words)
    {
        ArgumentNullException.ThrowIfNull(words);
        return !words.Contains('?', StringComparison.Ordinal) && !OnlyToKnow().IsMatch(words) && EveryTime().IsMatch(words);
    }

    /// <summary>«Appena gli ospiti escono» speaks of every stay, unless the words are about one of them.</summary>
    public static bool IsAboutEveryStay(string words)
    {
        ArgumentNullException.ThrowIfNull(words);
        return !words.Contains('?', StringComparison.Ordinal) && !OnlyToKnow().IsMatch(words) && !OneDay().IsMatch(words) && WhenGuests().IsMatch(words);
    }

    /// <summary>«Subito, oppure ogni volta?» to who asked for one thing: it is done now, and doing it always is another request.</summary>
    public static bool OffersEveryTime(SaidQuestion asked)
    {
        ArgumentNullException.ThrowIfNull(asked);
        return Always().IsMatch(string.Join('\n', (asked.Options ?? []).Select(option => option.Label).Prepend(asked.Text)));
    }

    [GeneratedRegex(@"\bogni volta\b|\bautomatic\w*|\bevery time\b|\bwhenever\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Always();

    [GeneratedRegex(
        @"\b(?:appena|quando|se|una volta che)\s+(?:(?:gli|i|un|una|qualche)\s+)?(?:ospit[ei]|client[ei]|qualcuno|persone)\s+(?:(?:se ne|mi|ci|ha|hanno|è|sono)\s+)*(?:esc\w+|uscit\w+|part\w+|va\w*|arriv\w+|lasci\w+|prenot\w+|cancell\w+|disdic\w+)"
        + @"|\b(?:appena|quando)\s+(?:esc|part|arriv)\w+\s+(?:gli ospiti|i clienti|un ospite|un cliente|qualcuno)\b"
        + @"|\b(?:when|as soon as|once|if)\s+(?:(?:the|a|an|my)\s+)?(?:guests?|somebody|someone|people)\s+(?:leaves?|checks? (?:in|out)|arrives?|departs?|books?|cancels?|goe?s?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WhenGuests();

    [GeneratedRegex(@"\b(?:oggi|stasera|stamattina|domani|dopodomani|today|tonight|tomorrow)\b|\d{1,2}[/.]\d{1,2}|\b\d{4}-\d{2}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OneDay();

    [GeneratedRegex(
        @"\b(?:dopo|prima di) ogni\b|\bad? ogni (?:arrivo|partenza|prenotazione|soggiorno)\b|\bogni (?:volta|giorno|sera|mattina|settimana|mese|luned|marted|mercoled|gioved|venerd|sabato|domenica)"
        + @"|\b(?:after|before) (?:every|each)\b|\bevery (?:time|day|evening|morning|week|month|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b|\bwhenever\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryTime();

    [GeneratedRegex(@"\A\W*(?:quant[oaie]|qual[ei]|cosa|che|chi|dimmi|mostra\w*|fammi vedere|how|what|which|who|show|tell me)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyToKnow();
}
