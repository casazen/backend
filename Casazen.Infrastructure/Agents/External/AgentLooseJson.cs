using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// What a small model writes in the place of JSON: the names without their quotes, as in a script, or one bracket less at the end. What it said is all there, and asking again gives
/// the same answer.
/// </summary>
internal static partial class AgentLooseJson
{
    private const int MostMissing = 4;

    public static string Strict(string text) => Closed(Quoted(text));

    /// <summary>A text is matched whole before any name, so what is inside it stays as it was written.</summary>
    internal static string Quoted(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Contains('{', StringComparison.Ordinal) ? NameOrText().Replace(text, match => match.Groups["name"].Success ? $"{match.Groups["before"].Value}\"{match.Groups["name"].Value}\"" : match.Value) : text;
    }

    /// <returns>The same text when nothing is missing at its end, or when it stopped in the middle of a value.</returns>
    public static string Closed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var start = text.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
            return text;

        var open = new Stack<char>();
        var isInText = false;
        for (var i = start; i < text.Length; i++)
        {
            var letter = text[i];
            if (isInText)
            {
                if (letter == '\\')
                    i++;
                else if (letter == '"')
                    isInText = false;
                continue;
            }

            switch (letter)
            {
                case '"':
                    isInText = true;
                    break;
                case '{':
                    open.Push('}');
                    break;
                case '[':
                    open.Push(']');
                    break;
                case '}' or ']' when open.Count == 0 || open.Pop() != letter:
                    return text;
            }
        }

        return isInText || open.Count is 0 or > MostMissing ? text : text[start..].TrimEnd() + string.Concat(open);
    }

    [GeneratedRegex(@"""(?:[^""\\]|\\.)*""|(?<before>[{,]\s*)(?<name>[A-Za-z_][A-Za-z0-9_]{0,60})(?=\s*:)", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex NameOrText();
}
