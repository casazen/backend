using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Assistant;

namespace Casazen.Infrastructure.Agents.Services;

internal sealed partial class AgentNameMatcher
{
    private const int MinWordLength = 3;

    private static readonly HashSet<string> NeverNames = new(StringComparer.Ordinal)
    {
        "ospite", "ospiti", "guest", "guests", "host", "airbnb", "booking", "vrbo", "expedia", "test", "reserved", "blocked", "signor", "signora", "sig",
        "mister", "mrs", "dott", "dottor", "dottoressa", "ing", "avv", "geom", "the", "and", "per", "con", "non",
    };

    // The words a trade name shares with everyday sentences: alone they say nothing about who the supplier is.
    private static readonly HashSet<string> TradeWords = new(StringComparer.Ordinal)
    {
        "pulizie", "pulizia", "pulito", "servizi", "servizio", "impresa", "ditta", "azienda", "societa", "cooperativa", "lavanderia", "biancheria", "idraulico",
        "idraulica", "elettricista", "elettrica", "giardinaggio", "giardini", "manutenzione", "manutenzioni", "casa", "case", "home", "homes", "house", "holiday",
        "vacanze", "affitti", "immobiliare", "immobili", "cleaning", "cleaners", "service", "services", "laundry", "group", "gruppo", "roma", "rome", "milano",
        "milan", "napoli", "naples", "firenze", "florence", "venezia", "venice", "torino", "bologna", "italia", "italy", "fornitore", "supplier",
    };

    private readonly Dictionary<string, List<Person>> _byWord = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Person> _byName = new(StringComparer.Ordinal);

    public void Add(AgentPersonKind kind, string? name, bool ofTheCase)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        var words = Tokens(LegalForm().Replace(name, " ")).Words.Select(token => token.Word).ToList();
        if (!words.Exists(word => IsSignificant(word, kind)) && words.Count < 2)
            return;

        var key = string.Join(' ', words.Order(StringComparer.Ordinal));
        if (_byName.TryGetValue(key, out var known))
        {
            known.OfTheCase |= ofTheCase;
            if (known.Kind == AgentPersonKind.Other)
                known.Kind = kind;
            return;
        }

        var person = new Person(key, kind, name.Trim(), words) { OfTheCase = ofTheCase };
        _byName[key] = person;
        foreach (var word in words.Distinct(StringComparer.Ordinal))
        {
            if (!_byWord.TryGetValue(word, out var people))
                _byWord[word] = people = [];
            people.Add(person);
        }
    }

    public Person? Of(string key) => _byName.GetValueOrDefault(key);

    public List<Match> Find(string text)
    {
        var matches = new List<Match>();
        if (_byWord.Count == 0)
            return matches;

        var (tokens, folded, origin) = Tokens(text);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!_byWord.TryGetValue(tokens[i].Word, out var people))
                continue;

            var longest = 0;
            var found = new List<Person>();
            foreach (var person in people)
            {
                var length = RunLength(person, tokens, i, folded);
                if (length == 0 || length < longest)
                    continue;
                if (length > longest)
                    found.Clear();

                longest = length;
                found.Add(person);
            }

            if (longest == 0)
                continue;

            if (found.Count > 1 && found.Where(person => person.OfTheCase).ToList() is [var concerned])
                found = [concerned];

            var end = origin[tokens[i + longest - 1].End - 1] + 1;
            while (end < text.Length && PersonNameText.IsCombiningMark(text[end]))
                end++;
            matches.Add(new Match(origin[tokens[i].Start], end, found, longest == found[0].Words.Count && found.Count == 1));
            i += longest - 1;
        }

        return matches;
    }

    /// <summary>The words of a text that could belong to a name, and the pairs that could be one surname («de luca»), lower case.</summary>
    public static IEnumerable<string> Terms(string text)
    {
        var (tokens, folded, _) = Tokens(text);
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var isParticle = PersonNameText.Particles.Contains(token.Word);
            if (token.Word.Length >= MinWordLength && !isParticle && !NeverNames.Contains(token.Word) && !token.Word.Any(char.IsDigit))
                yield return token.Word;
            if (i + 1 < tokens.Count && (isParticle || (token.Capital && tokens[i + 1].Capital)) && Touch(token, tokens[i + 1], folded))
                yield return $"{token.Word} {tokens[i + 1].Word}";
        }
    }

    private static int RunLength(Person person, List<Token> tokens, int start, string folded)
    {
        var first = tokens[start];
        if (!first.Capital && !IsSignificant(first.Word, person.Kind))
            return 0;

        var left = new List<string>(person.Words);
        var length = 0;
        while (start + length < tokens.Count
               && (length == 0 || Touch(tokens[start + length - 1], tokens[start + length], folded))
               && left.Remove(tokens[start + length].Word))
            length++;

        while (length > 1 && left.Count > 0 && PersonNameText.Particles.Contains(tokens[start + length - 1].Word))
            length--;

        var run = tokens.GetRange(start, length);
        var significant = run.Where(token => IsSignificant(token.Word, person.Kind)).ToList();
        var capital = run.Exists(token => token.Capital);
        if (length > 1 && length == person.Words.Count && (capital || person.OfTheCase))
            return length;

        // Outside the case at hand a single word counts only with its capital letter: «la costa» is not the guest Costa.
        return significant.Count switch
        {
            0 => 0,
            1 => person.OfTheCase || significant[0].Capital ? length : 0,
            _ => length,
        };
    }

    private static bool Touch(Token left, Token right, string folded)
    {
        var gap = right.Start - left.End;
        return gap is > 0 and <= 3 && folded.AsSpan(left.End, gap).IndexOfAnyExcept(" '.,-\u00A0") < 0;
    }

    private static bool IsSignificant(string word, AgentPersonKind kind) =>
        word.Length >= MinWordLength
        && !PersonNameText.Particles.Contains(word)
        && !NeverNames.Contains(word)
        && !(kind == AgentPersonKind.Supplier && TradeWords.Contains(word));

    private static (List<Token> Words, string Folded, int[] Origin) Tokens(string text)
    {
        var (folded, origin) = PersonNameText.Fold(text);
        var words = new List<Token>();
        foreach (var match in Word().EnumerateMatches(folded))
        {
            words.Add(new Token(
                folded.Substring(match.Index, match.Length).ToLowerInvariant(),
                match.Index,
                match.Index + match.Length,
                !char.IsLower(folded[match.Index]) && !char.IsDigit(folded[match.Index])));
        }

        return (words, folded, origin);
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"\bs\.?\s?(?:r\.?\s?l\.?(?:\s?s\b\.?)?|p\.?\s?a\b\.?|n\.?\s?c\b\.?|a\.?\s?s\b\.?)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegalForm();

    internal sealed class Person(string key, AgentPersonKind kind, string name, List<string> words)
    {
        public string Key { get; } = key;

        public AgentPersonKind Kind { get; set; } = kind;

        public string Name { get; } = name;

        public List<string> Words { get; } = words;

        public bool OfTheCase { get; set; }
    }

    internal readonly record struct Match(int Start, int End, IReadOnlyList<Person> People, bool IsWholeName);

    private readonly record struct Token(string Word, int Start, int End, bool Capital);
}
