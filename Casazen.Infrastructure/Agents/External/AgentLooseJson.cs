using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// What a small model writes in the place of JSON: the names without their quotes, as in a script, the members without the bracket that opens them, or one bracket less at the end.
/// What it said is all there, and asking again gives the same answer.
/// </summary>
internal static partial class AgentLooseJson
{
    private const int MostMissing = 4;

    public static string Strict(string text) => Closed(Quoted(Opened(text)));

    /// <summary>«status: "ask", question: {…}»: the first member says that an object begins, and <see cref="Closed"/> ends it.</summary>
    internal static string Opened(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return FirstMember().Match(text) is { Success: true } first && !IsALabel(text, first.Index + first.Length - 1) ? $"{{{text.TrimStart()}" : text;
    }

    // «Answer: {…}»: a word before the whole answer. With the bracket added it would be read as an object that holds the answer, and not as the answer.
    private static bool IsALabel(string text, int value) => text[value] is '{' or '[' && !text.AsSpan(EndOf(text, value)).TrimStart().StartsWith(",", StringComparison.Ordinal);

    private static int EndOf(string text, int start)
    {
        var depth = 0;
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

            if (letter == '"')
                isInText = true;
            else if (letter is '{' or '[')
                depth++;
            else if (letter is '}' or ']' && --depth == 0)
                return i + 1;
        }

        return text.Length;
    }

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

    // A value of JSON after the name: «Nota: domani» is a sentence.
    [GeneratedRegex(@"^\s*""?[A-Za-z_][A-Za-z0-9_]{0,60}""?\s*:\s*(?:""|\{|\[|-?\d|(?:true|false|null)\b)", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex FirstMember();
}
