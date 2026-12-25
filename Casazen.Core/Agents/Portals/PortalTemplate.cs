using System.Text.RegularExpressions;

namespace Casazen.Core.Agents.Portals;

/// <summary>Fills «{period.month}» and the like in the texts of a card. A value is only ever a value: it is never read again for other names.</summary>
public static partial class PortalTemplate
{
    public static IEnumerable<string> Names(string text) => Placeholder().Matches(text).Select(match => match.Groups[1].Value);

    public static string Fill(string text, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return Placeholder().Replace(text, match => values.TryGetValue(match.Groups[1].Value, out var value) ? value : throw new PortalInputMissingException(match.Groups[1].Value));
    }

    /// <summary>The same in an address, where a value must not add a path or a parameter of its own.</summary>
    public static string FillAddress(string url, IReadOnlyDictionary<string, string> values) =>
        Fill(url, values.ToDictionary(value => value.Key, value => Uri.EscapeDataString(value.Value), StringComparer.Ordinal));

    [GeneratedRegex(@"\{([a-z][A-Za-z]*(?:\.[A-Za-z0-9]+)?)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}

public sealed class PortalInputMissingException(string name) : Exception($"No value for {name}")
{
    public string Name { get; } = name;
}
