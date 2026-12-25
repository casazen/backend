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

    [GeneratedRegex(
        @"\b(?:dopo|prima di) ogni\b|\bad? ogni (?:arrivo|partenza|prenotazione|soggiorno)\b|\bogni (?:volta|giorno|sera|mattina|settimana|mese|luned|marted|mercoled|gioved|venerd|sabato|domenica)"
        + @"|\b(?:after|before) (?:every|each)\b|\bevery (?:time|day|evening|morning|week|month|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b|\bwhenever\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryTime();

    [GeneratedRegex(@"\A\W*(?:quant[oaie]|qual[ei]|cosa|che|chi|dimmi|mostra\w*|fammi vedere|how|what|which|who|show|tell me)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyToKnow();
}
