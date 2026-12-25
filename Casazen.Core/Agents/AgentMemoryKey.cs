using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Casazen.Core.Search;

namespace Casazen.Core.Agents;

/// <summary>
/// What a memory is about, in a form that can be compared and searched: the topics from a closed list, the values that can differ (hours, numbers, a «no», «first», «only») and
/// a digest of the other words. The text is encrypted and the key is not, so the words that may name a person are never in the key.
/// </summary>
public sealed partial record AgentMemoryKey(IReadOnlyList<string> Topics, IReadOnlyList<string> Values, string Rest)
{
    public const string No = "no";
    public const string First = "first";
    public const string Only = "only";
    public const string Always = "always";

    private const char Separator = '|';
    private const char NumberMark = 'n';
    private const int MaxTopics = 8;
    private const int MaxValues = 6;
    private const int DigestLength = 10;

    private static readonly string[] Markers = [First, Only, Always];

    /// <param name="text">What the person wrote.</param>
    /// <param name="orgId">The digest of a word is different in every organization: it cannot be matched from outside.</param>
    /// <param name="subject">The name the memory is about: it is already in the subject, so it does not make two memories different.</param>
    public static AgentMemoryKey Of(string text, Guid orgId, string? subject = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        var values = new SortedSet<string>(StringComparer.Ordinal);
        var plain = TimePattern().Replace(text.ToLowerInvariant(), match =>
        {
            if (Time(match) is not { } time)
                return match.Value;

            values.Add(time);
            return " ";
        });
        plain = NumberPattern().Replace(plain, match =>
        {
            var number = decimal.Parse(match.Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            values.Add(NumberMark + number.ToString("0.##", CultureInfo.InvariantCulture));
            return " ";
        });

        var topics = new SortedSet<string>(StringComparer.Ordinal);
        var rest = new SortedSet<string>(StringComparer.Ordinal);
        var known = SearchText.Fold(subject).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var word in AgentMemoryVocabulary.Words(plain))
        {
            if (known.Contains(word) || AgentMemoryVocabulary.IsFiller(word))
                continue;
            if (AgentMemoryVocabulary.MarkerOf(word) is { } marker)
                values.Add(marker);
            else if (AgentMemoryVocabulary.TopicOf(word) is { } topic)
                topics.Add(topic);
            else
                rest.Add(AgentMemoryVocabulary.Stem(word));
        }

        // Only common words: they are all there is to tell this memory from another one.
        if (topics.Count + values.Count + rest.Count == 0)
            rest.UnionWith(AgentMemoryVocabulary.Words(plain));

        return new AgentMemoryKey([.. topics.Take(MaxTopics)], [.. values.Take(MaxValues)], Digest(orgId, rest));
    }

    /// <summary>The key of something CasaZen noticed: the same a person would get by writing it in plain words.</summary>
    public static AgentMemoryKey Noticed(IEnumerable<string> topics, params string[] values) =>
        new([.. topics.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], [.. values.Order(StringComparer.Ordinal)], string.Empty);

    public static AgentMemoryKey Parse(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var parts = key.Split(Separator);
        return new AgentMemoryKey(Split(parts[0]), parts.Length > 1 ? Split(parts[1]) : [], parts.Length > 2 ? parts[2] : string.Empty);
    }

    public override string ToString() => string.Join(Separator, string.Join(' ', Topics), string.Join(' ', Values), Rest);

    public IReadOnlyList<string> Times => [.. Values.Where(value => value.Contains(':', StringComparison.Ordinal))];

    public IReadOnlyList<string> Numbers => [.. Values.Where(value => value[0] == NumberMark && value.Length > 1 && char.IsAsciiDigit(value[1])).Select(value => value[1..])];

    public bool IsAbout(params string[] topics) => Topics.Count == topics.Length && Topics.All(topic => topics.Contains(topic, StringComparer.Ordinal));

    /// <summary>
    /// Two memories on the same topics that cannot both be true: another hour, another amount, a «no» against a «yes», or two different «firsts». It prefers a question too many
    /// to a silent choice, so the other words do not count when the values already differ.
    /// </summary>
    public bool Contradicts(AgentMemoryKey other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Topics.Count == 0 || !Topics.SequenceEqual(other.Topics, StringComparer.Ordinal))
            return false;

        return Differ(Times, other.Times)
               || Differ(Numbers, other.Numbers)
               || Values.Contains(No) != other.Values.Contains(No)
               || (Rest != other.Rest && Markers.Any(marker => Values.Contains(marker) && other.Values.Contains(marker)));
    }

    /// <summary>Both put somebody first in the same situation: about two different people that is a contradiction too.</summary>
    public bool CompetesWith(AgentMemoryKey other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Topics.Count > 0
               && Topics.SequenceEqual(other.Topics, StringComparer.Ordinal)
               && Values.Contains(No) == other.Values.Contains(No)
               && Markers.Any(marker => Values.Contains(marker) && other.Values.Contains(marker));
    }

    private static bool Differ(IReadOnlyList<string> one, IReadOnlyList<string> two) => one.Count > 0 && two.Count > 0 && !one.SequenceEqual(two, StringComparer.Ordinal);

    private static string[] Split(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string Digest(Guid orgId, IReadOnlyCollection<string> words) => words.Count == 0
        ? string.Empty
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{orgId:N}:{string.Join(' ', words)}")))[..DigestLength];

    private static string? Time(Match match)
    {
        var minutes = match.Groups["m"];
        if (!match.Groups["lead"].Success && !match.Groups["half"].Success && !(minutes.Success && match.Groups["colon"].Success))
            return null;

        var hour = int.Parse(match.Groups["h"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        if (match.Groups["half"].Value == "pm" && hour < 12)
            hour += 12;
        else if (match.Groups["half"].Value == "am" && hour == 12)
            hour = 0;
        return string.Create(CultureInfo.InvariantCulture, $"{hour:00}:{(minutes.Success ? minutes.Value : "00")}");
    }

    [GeneratedRegex(
        @"(?<![\d.,:])(?:\b(?<lead>alle|dalle|delle|ore|(?:dopo|entro|verso|tra|fra)\s+le|at|by|after|before|until|from)\s+(?:ore\s+)?)?(?<h>[01]?\d|2[0-3])(?:(?:(?<colon>:)|\.)(?<m>[0-5]\d))?(?:\s*(?<half>am|pm)\b)?(?![\d:]|[.,]\d|\s*(?:€|eur|chf|%|giorni|notti|persone|ospiti|days|nights|people|guests))",
        RegexOptions.CultureInvariant)]
    private static partial Regex TimePattern();

    [GeneratedRegex(@"(?<!\d)\d{1,9}(?:[.,]\d{1,4})?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();
}
