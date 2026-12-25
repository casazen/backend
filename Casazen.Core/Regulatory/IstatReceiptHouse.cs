namespace Casazen.Core.Regulatory;

/// <summary>Of which house a receipt speaks. Regions write it in their own way: a receipt that could be of another house is of none.</summary>
public sealed record IstatReceiptHouse(string Name, string? Cin, string? RegionalCode)
{
    private const int ShortestCode = 5;
    private const int ShortestName = 6;
    private const int ShortestOtherName = 3;
    private static readonly string[] CodeLabels = ["CIR", "CIS", "CIPAT", "CIU", "REGIONALE"];
    private static readonly char[] InsideNames = ['-', '\'', '’', '.', ','];

    /// <summary>The other houses of the client: a name that begins the name of another one says nothing by itself.</summary>
    public IReadOnlyList<IstatReceiptHouse> Others { get; init; } = [];

    public bool IsNamedIn(IReadOnlyList<ReceiptWord> words, IReadOnlyList<string> text)
    {
        ArgumentNullException.ThrowIfNull(words);
        ArgumentNullException.ThrowIfNull(text);

        var cins = words.Select(word => CinFormat.Normalize(word.Text.Trim(',', '.', ';', ':', '(', ')'))).Where(CinFormat.IsValid).ToHashSet(StringComparer.Ordinal);
        if (cins.Count > 0)
            return CinFormat.Normalize(Cin) is { } own && cins.SetEquals([own]);

        var othersCodes = Others.Select(other => CodeOf(other.RegionalCode)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var codes = CodesIn(words, othersCodes);
        if (CodeOf(RegionalCode) is { } code && codes.Count > 0)
            return codes.SetEquals([code]);
        return !codes.Overlaps(othersCodes) && IsTheOnlyNameIn(text);
    }

    private HashSet<string> CodesIn(IReadOnlyList<ReceiptWord> words, HashSet<string> othersCodes)
    {
        var own = CodeOf(RegionalCode);
        // Without letters the shape is the one of any date or protocol number.
        var shape = own is not null && own.Any(char.IsLetter) ? ShapeOf(own) : null;
        var plain = words.Select(word => Plain(word.Text)).ToList();
        return plain.Where((word, at) => word == own || othersCodes.Contains(word) || (shape is not null && ShapeOf(word) == shape)
                                         || (at > 0 && CodeLabels.Contains(plain[at - 1]) && word.Length >= ShortestCode && word.Any(char.IsDigit)))
            .ToHashSet(StringComparer.Ordinal);
    }

    private bool IsTheOnlyNameIn(IReadOnlyList<string> text)
    {
        var name = PartsOf(Name);
        if (name.Sum(part => part.Length) < ShortestName)
            return false;

        var words = text.SelectMany(PartsOf).ToList();
        var own = PlacesOf(name, words);
        // «Casa Blu» is inside «Casa Blu 2»: only the longest name written there counts.
        return own.Count > 0 && Others.Select(other => PartsOf(other.Name)).Where(other => other.Sum(part => part.Length) >= ShortestOtherName)
            .All(other => PlacesOf(other, words).All(at => other.Count < name.Count && own.Any(start => start <= at && at + other.Count <= start + name.Count)));
    }

    private static List<int> PlacesOf(List<string> name, List<string> words) =>
        [.. Enumerable.Range(0, Math.Max(0, words.Count - name.Count + 1)).Where(start => words.Skip(start).Take(name.Count).SequenceEqual(name))];

    private static List<string> PartsOf(string text) =>
        [.. text.Split([' ', .. InsideNames], StringSplitOptions.RemoveEmptyEntries).Select(Plain).Where(part => part.Length > 0)];

    private static string? CodeOf(string? regionalCode) => Plain(regionalCode) is { Length: >= ShortestCode } code ? code : null;

    private static string ShapeOf(string code) => string.Concat(code.Select(letter => char.IsDigit(letter) ? '9' : 'A'));

    private static string Plain(string? text) => string.Concat((text ?? string.Empty).Where(char.IsLetterOrDigit)).ToUpperInvariant();
}
