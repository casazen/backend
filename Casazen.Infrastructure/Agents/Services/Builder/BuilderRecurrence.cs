using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Whether somebody asks for something to be done every time. The words are enough, and a model that takes it for a job of now does it once and forgets it.</summary>
internal static partial class BuilderRecurrence
{
    private const string Months =
        "(?:gennaio|febbraio|marzo|aprile|maggio|giugno|luglio|agosto|settembre|ottobre|novembre|dicembre"
        + @"|january|february|march|april|may|june|july|august|september|october|november|december)\b";

    // «Ogni sabato di agosto» are days that can be counted: the job is done once, on those days. A flow made of them would go on every Saturday after August too.
    public static bool IsAskedFor(string words)
    {
        ArgumentNullException.ThrowIfNull(words);
        return !words.Contains('?', StringComparison.Ordinal) && !OnlyToKnow().IsMatch(words) && EveryTime().IsMatch(DaysOfAPeriod().Replace(words, " "));
    }

    /// <summary>«Appena gli ospiti escono» speaks of every stay, unless the words are about one of them.</summary>
    public static bool IsAboutEveryStay(string words)
    {
        ArgumentNullException.ThrowIfNull(words);
        return !words.Contains('?', StringComparison.Ordinal) && !OnlyToKnow().IsMatch(words) && !IsAboutOneDay(words) && WhenGuests().IsMatch(words);
    }

    public static bool IsAboutOneDay(string words) => OneDay().IsMatch(words);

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

    [GeneratedRegex(
        @"\b(?:ieri|oggi|stasera|stamattina|domani|dopodomani|yesterday|today|tonight|tomorrow)\b|\b\d{4}-\d{2}-\d{2}\b"
        + @"|\b(?:0?[1-9]|[12]\d|3[01])[/.-](?:0?[1-9]|1[012])\b"
        + @"|\b\d{1,2}(?:st|nd|rd|th|°|º)?\s+(?:di\s+|of\s+)?(?:" + BuilderDaysRead.Months + @")\b"
        + @"|\b(?:" + BuilderDaysRead.MonthsBefore + @"|may|apr|mar)\s+\d{1,2}(?:st|nd|rd|th)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OneDay();

    [GeneratedRegex(
        @"\b(?:dopo|prima di) ogni\b|\bad? ogni (?:arrivo|partenza|prenotazione|soggiorno)\b|\bogni (?:volta|giorno|sera|mattina|settimana|mese|luned|marted|mercoled|gioved|venerd|sabato|domenica)"
        + @"|\b(?:after|before) (?:every|each)\b|\bevery (?:time|day|evening|morning|week|month|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b|\bwhenever\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryTime();

    [GeneratedRegex(@"\A\W*(?:quant[oaie]|qual[ei]|cosa|che|chi|dimmi|mostra\w*|fammi vedere|how|what|which|who|show|tell me)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyToKnow();

    // «Dalle 8 alle 10» and «from 8 to 10» are hours of every day, so only a day of the month or the name of a month closes the period.
    [GeneratedRegex(
        @"\b(?:ogni (?:giorno|sera|mattina|notte|settimana|luned\w*|marted\w*|mercoled\w*|gioved\w*|venerd\w*|sabato|domenica)|every (?:day|evening|morning|night|week|monday|tuesday|wednesday|thursday|friday|saturday|sunday))\b"
        + @"(?:\s+(?:e|ed|o|and|or)\s+\w+)?\s+"
        + @"(?:(?:(?:di|del|nel|in|a|ad|per tutto|of|during|throughout|for all of)\s+(?:(?:il|the)\s+)?(?:(?:mese di|month of)\s+)?|d['’]\s*)" + Months
        + @"|(?:(?:di|del|della|dell['’]|nel|nella|in|of|during)\s*)?(?:(?:la|il|the)\s+)?(?:quest[oa'’]|prossim[oa]|this|next|coming)\s*(?:settimana|mese|week|month)\b"
        + @"|(?:(?:di|del|della|nel|nella)\s+)?(?:(?:la|il)\s+)?(?:settimana|mese) prossim[oa]\b"
        + @"|(?:dal(?:l['’])?|fino al(?:l['’])?|tra il)\s*\d"
        + @"|(?:from|until|till|through|between)\s+(?:the\s+)?(?:\d{1,2}(?:st|nd|rd|th)\b|(?:\d{1,2}\s+(?:of\s+)?)?" + Months + "))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DaysOfAPeriod();
}
