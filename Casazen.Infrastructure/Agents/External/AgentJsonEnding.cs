namespace Casazen.Infrastructure.Agents.External;

/// <summary>A small model often stops one bracket too early: what it said is all there, and asking again gives the same answer.</summary>
internal static class AgentJsonEnding
{
    private const int MostMissing = 4;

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
}
