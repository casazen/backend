using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Memory;

namespace Casazen.Infrastructure.Agents;

/// <summary>
/// The words of what CasaZen noticed: AgentLearningTexts.resx (Italian) and .en.resx (English), with the same keys and the same facts. A text is chosen from the most precise to
/// the plainest, and one whose facts are not all known is skipped, so a sentence with a hole never comes out.
/// </summary>
public static partial class AgentLearningTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.AgentLearningTexts";

    /// <summary>What a corrected flow does differently, as it was written in the two languages.</summary>
    public const string ItalianWhatFact = "whatIt";

    public const string EnglishWhatFact = "whatEn";

    /// <summary>How the Builder's drafts were corrected, in codes separated by a comma.</summary>
    public const string CorrectionsFact = "corrections";

    private const string UnknownCategory = "Category_other";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(AgentLearningTexts).Assembly);

    /// <summary>What a person wrote, or the sentence of what CasaZen noticed. <c>null</c> when the thing it speaks of has no name any longer.</summary>
    public static string? Memory(AgentMemoryValue value, string? subject, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Text is not null || value.Code is null)
            return value.Text;

        var facts = FactsOf(value, culture);
        facts["subject"] = subject;
        return Find([$"Memory_{value.Code}_Context", $"Memory_{value.Code}"], facts, culture);
    }

    /// <summary>Where a memory comes from, when CasaZen noticed it («Ha rifiutato 4 lunedì su 4»).</summary>
    public static string? Source(AgentMemoryValue value, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Code is null ? null : Find([$"Source_{value.Code}"], FactsOf(value, culture), culture);
    }

    public static string Title(AutomationPattern pattern, AutomationSuggestionNames names, CultureInfo culture) => Of("Title", pattern, names, culture);

    public static string Detail(AutomationPattern pattern, AutomationSuggestionNames names, CultureInfo culture) => Of("Detail", pattern, names, culture);

    public static string When(AutomationPattern pattern, AutomationSuggestionNames names, CultureInfo culture) => Of("When", pattern, names, culture);

    public static string What(AutomationPattern pattern, AutomationSuggestionNames names, CultureInfo culture) => Of("What", pattern, names, culture);

    /// <summary>The first sentence of the request, as the person would have written it.</summary>
    public static string Request(AutomationPattern pattern, AutomationSuggestionNames names, CultureInfo culture) => Of("Request", pattern, names, culture);

    private static string Of(string part, AutomationPattern pattern, AutomationSuggestionNames names, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(names);

        var action = string.Concat(pattern.ActionCode.Split('.').Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
        string?[] variants =
        [
            pattern.IsWeekly ? "_NamedWeekly" : null,
            pattern.IsWeekly ? "_HouseWeekly" : null,
            pattern.IsWeekly ? "_Weekly" : null,
            pattern.Situation.Contains(OperatorActionConditions.LateArrival) ? "_Late" : null,
            pattern.Situation.Contains(OperatorActionConditions.WeekendNights) ? "_Weekend" : null,
            names.Choice is null ? null : "_Named",
            names.Property is null ? null : "_House",
            string.Empty,
        ];
        var keys = variants.OfType<string>().SelectMany(variant => new[] { $"{part}_{action}{variant}", $"{part}{variant}" });
        return Find(keys, FactsOf(pattern, names, culture), culture)
               ?? throw new MissingManifestResourceException($"No text for '{part}' of '{pattern.ActionCode}' in {ResourceName}.");
    }

    private static Dictionary<string, string?> FactsOf(AutomationPattern pattern, AutomationSuggestionNames names, CultureInfo culture) => new(StringComparer.Ordinal)
    {
        ["count"] = pattern.Count.ToString(culture),
        ["window"] = pattern.WindowDays.ToString(culture),
        ["name"] = names.Choice,
        ["house"] = names.Property,
        ["moment"] = Word("Moment_", pattern.Moment, culture),
        ["short"] = Word("Short_", pattern.Moment, culture),
        ["day"] = Word("Day_", pattern.Weekday, culture),
        ["days"] = Word("Days_", pattern.Weekday, culture),
        ["theDay"] = Word("TheDay_", pattern.Weekday, culture),
        ["category"] = Code(pattern, OperatorActionConditions.CategoryPrefix) is { } category ? Word("Category_", category, culture) ?? Resources.GetString(UnknownCategory, culture) : null,
    };

    private static Dictionary<string, string?> FactsOf(AgentMemoryValue value, CultureInfo culture)
    {
        var facts = (value.Facts ?? new Dictionary<string, string>()).ToDictionary(fact => fact.Key, fact => (string?)fact.Value, StringComparer.Ordinal);
        var day = facts.GetValueOrDefault(AgentHabitObserver.DayFact);
        facts["what"] = facts.GetValueOrDefault(culture.TwoLetterISOLanguageName == "en" ? EnglishWhatFact : ItalianWhatFact);
        facts["changes"] = facts.GetValueOrDefault(CorrectionsFact) is { } corrections ? ChangesOf(corrections, culture) : null;
        facts["days"] = Word("Days_", day, culture);
        facts["theDay"] = Word("TheDay_", day, culture);
        facts[GuestRequestCounter.TopicFact] = Word("Topic_", facts.GetValueOrDefault(GuestRequestCounter.TopicFact), culture);
        facts[GuestRequestCounter.ContextFact] = Word("Context_", facts.GetValueOrDefault(GuestRequestCounter.ContextFact), culture);
        return facts;
    }

    private static string ChangesOf(string corrections, CultureInfo culture) => string.Join(", ", corrections.Split(',')
        .Select(code => code.Split(':', 2))
        .Select(code => Word("Change_", code[0], culture)?.Replace("{value}", code.ElementAtOrDefault(1), StringComparison.Ordinal))
        .OfType<string>()
        .Distinct(StringComparer.Ordinal));

    private static string? Code(AutomationPattern pattern, string prefix) =>
        pattern.Situation.FirstOrDefault(code => code.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    private static string? Word(string prefix, string? code, CultureInfo culture) => code is null ? null : Resources.GetString(prefix + code, culture);

    private static string? Find(IEnumerable<string> keys, Dictionary<string, string?> facts, CultureInfo culture)
    {
        foreach (var key in keys)
        {
            if (Resources.GetString(key, culture) is not { } text)
                continue;

            var complete = true;
            var sentence = Fact().Replace(text, match =>
            {
                var fact = facts.GetValueOrDefault(match.Groups[1].Value);
                complete &= !string.IsNullOrEmpty(fact);
                return fact ?? string.Empty;
            });
            if (complete)
                return sentence;
        }

        return null;
    }

    [GeneratedRegex(@"\{(\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Fact();
}
