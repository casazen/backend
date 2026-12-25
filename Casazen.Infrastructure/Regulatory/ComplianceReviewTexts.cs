using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Casazen.Core.Regulatory.Contracts;

namespace Casazen.Infrastructure.Regulatory;

/// <summary>
/// The sentence of each problem of the evening check: ComplianceReviewTexts.resx (Italian) and .en.resx (English), with the same keys. Numbers and dates only, never who the guests are.
/// </summary>
public static partial class ComplianceReviewTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Regulatory.ComplianceReviewTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(ComplianceReviewTexts).Assembly);

    public static string Of(ReviewProblem problem, DateOnly today, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(problem);
        ArgumentNullException.ThrowIfNull(culture);

        var facts = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["day"] = problem.Day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            ["month"] = problem.Day.ToString("MMMM yyyy", culture),
            ["days"] = problem.IstatDays.ToString(culture),
            ["expected"] = problem.Expected?.ToString(culture),
            ["found"] = problem.Found?.ToString(culture),
            ["others"] = (problem.BookingIds.Count - 1).ToString(culture),
            ["last"] = problem.LastDay?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
        };
        List<string> keys = [$"Problem_{problem.Code}"];
        if (problem.BookingIds.Count > 1)
            keys.Add(problem.BookingIds.Count == 2 ? "OneMore" : "Others");
        if (problem.IsExpiring(today))
            keys.Add("Expiring");
        return string.Join(' ', keys.Select(key => Fact().Replace(
            Of(key, culture),
            match => facts[match.Groups[1].Value] ?? throw new InvalidOperationException($"The problem '{problem.Code}' does not say its '{match.Groups[1].Value}'."))));
    }

    /// <summary>The evening in numbers. What waits is said apart from what is proven.</summary>
    public static string Summary(ComplianceReview review, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(culture);

        var text = string.Format(
            culture, Of("Summary", culture), review.Arrivals.Count, review.Arrivals.Count(a => a.State == ComplianceReviewState.Proven),
            review.Arrivals.Count(a => a.State == ComplianceReviewState.Waiting), review.Arrivals.Count(a => a.State == ComplianceReviewState.ToCheck),
            review.IstatMonths.Count(m => m.State == ComplianceReviewState.ToCheck));
        return review.Problems.Count == 0 ? text : $"{text} {Of("SummaryActivities", culture)}";
    }

    public static CultureInfo CultureOf(string? language) => CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it");

    private static string Of(string key, CultureInfo culture) =>
        Resources.GetString(key, culture) ?? throw new MissingManifestResourceException($"No text for '{key}' in {ResourceName}.");

    [GeneratedRegex(@"\{(\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Fact();
}
