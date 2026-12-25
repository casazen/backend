using System.Text.RegularExpressions;

namespace Casazen.Core.Agents;

/// <summary>Recognizes «Ricordati che…» and its variants, and takes out what has to be remembered. «Ricorda a Marco di…» and «ricordamelo domani» are something to do, not to know.</summary>
public static partial class AgentMemoryRequestText
{
    public static bool TryRead(string? message, out string memory)
    {
        memory = string.Empty;
        if (string.IsNullOrWhiteSpace(message) || Opening().Match(message.Trim()) is not { Success: true } match)
            return false;

        var what = match.Groups["what"].Value.Trim().TrimEnd('.', '!', ' ');
        if (what.Length == 0 || OneOff().IsMatch(what))
            return false;

        memory = char.ToUpperInvariant(what[0]) + what[1..];
        return true;
    }

    [GeneratedRegex(
        @"^(?:(?:ok|ciao|hi|hey|ehi|per\s+favore|please|casazen)[\s,:!]+)*"
        + @"(?:(?:ricordati|ricorda|ricordatevi|tieni\s+(?:a\s+mente|presente|conto)|segnati|segna|non\s+dimenticar(?:e|ti)|sappi|remember|keep\s+in\s+mind|note|don.?t\s+forget|bear\s+in\s+mind)"
        + @"(?:\s+(?:che|di|del\s+fatto\s+che|that|to)\s+|\s*:\s*)"
        + @"|(?:da|d.)\s*(?:ora|adesso)\s+in\s+poi[\s,:]+|from\s+now\s+on[\s,:]+)(?<what>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Opening();

    [GeneratedRegex(@"\b(?:oggi|stasera|stamattina|stanotte|domani|dopodomani|fra\s+poco|tra\s+poco|today|tonight|tomorrow|this\s+(?:morning|afternoon|evening))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OneOff();
}
