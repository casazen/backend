using System.Text.RegularExpressions;

namespace Casazen.Core.Agents.Improvement;

/// <summary>The identifiers written in the words of a flow: the AI needs them to name a supplier, a person does not want to see them.</summary>
public static partial class AgentMentions
{
    public static IEnumerable<Guid> In(string text) => Identifier().Matches(text).Select(match => Guid.Parse(match.Value));

    public static string Without(string text) => Identifier().Replace(text, " ");

    /// <summary>The words as a person reads them: the identifier next to a name goes away, one left alone becomes the name.</summary>
    public static string Readable(string text, IReadOnlyDictionary<Guid, string> names)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(names);

        return Identifier().Replace(Bracketed().Replace(text, string.Empty), match => names.GetValueOrDefault(Guid.Parse(match.Value), "…"));
    }

    [GeneratedRegex(@"(?<![0-9A-Za-z])[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\s*[(\[]\s*(?:id\s*:?\s*)?[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\s*[)\]]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Bracketed();
}
