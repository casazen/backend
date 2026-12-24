namespace Casazen.Core.Dashboard.Reports;

public sealed record ReportRating(Guid PropertyId, DateOnly Day, decimal Rating, IReadOnlyList<ReportCategoryRating> Categories);

public sealed record ReportCategoryRating(string Category, decimal Rating);

public enum ReportMessageAuthor
{
    Guest,
    Person,
    Automatic,
}

public sealed record ReportThreadMessage(Guid ThreadId, DateTime At, ReportMessageAuthor Author);

public sealed record ReportCheckIn(Guid BookingId, bool CompletedOnlineBeforeArrival);

public sealed record ReportGuestStays(string GuestKey, int StaysUntilPeriodEnd);

public sealed record ReportGuestFigures(
    decimal? AverageRating,
    int ReviewCount,
    int? MedianReplyMinutes,
    int ReplyCount,
    decimal? OnlineCheckInRate,
    int StayCount,
    decimal? ReturningRate,
    int GuestCount,
    decimal? ExtrasSold);

public sealed record ReportPropertyRating(Guid PropertyId, string PropertyName, decimal Rating, int ReviewCount);

public sealed record ReportOriginShare(string? CountryCode, decimal Share);

public sealed record ReportCategoryRow(
    string Category, decimal Rating, decimal? Previous, int RatingCount, string? BestProperty, string? WorstProperty);

public sealed record ReportUnansweredReviews(int Count, int? OldestDays);

public sealed record ReportGuestsView(
    ReportPeriod RatingsPeriod,
    ReportGuestFigures Total,
    ReportGuestFigures? Previous,
    ReportUnansweredReviews Unanswered,
    IReadOnlyList<ReportPropertyRating> Ratings,
    IReadOnlyList<ReportOriginShare> Origins,
    IReadOnlyList<ReportCategoryRow> Categories,
    bool AmountsHidden);

public static class ReportGuestRules
{
    public const int RatingMonths = 12;

    // The origins come from the documents of the guests: below this many people a country could point at one family.
    public const int MinOriginGroup = 5;

    public const int MaxOriginCountries = 5;

    // One vote does not make a house the best or the worst.
    public const int MinRatingsPerProperty = 3;

    public static ReportPeriod RatingsPeriodOf(ReportPeriod period, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(period);

        var last = period.To < today ? period.To : today;
        return new ReportPeriod(last.AddMonths(-RatingMonths).AddDays(1), last);
    }

    public static decimal? AverageRating(IReadOnlyCollection<ReportRating> ratings)
    {
        ArgumentNullException.ThrowIfNull(ratings);
        return ratings.Count == 0 ? null : OneDecimal(ratings.Average(r => r.Rating));
    }

    public static IReadOnlyList<ReportPropertyRating> ByProperty(IEnumerable<ReportRating> ratings, IReadOnlyDictionary<Guid, string> properties)
    {
        ArgumentNullException.ThrowIfNull(ratings);
        ArgumentNullException.ThrowIfNull(properties);

        return ratings
            .Where(r => properties.ContainsKey(r.PropertyId))
            .GroupBy(r => r.PropertyId)
            .Select(g => (Average: g.Average(r => r.Rating), Row: new ReportPropertyRating(g.Key, properties[g.Key], OneDecimal(g.Average(r => r.Rating)), g.Count())))
            .OrderByDescending(r => r.Average)
            .ThenBy(r => r.Row.PropertyName, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Row)
            .ToList();
    }

    public static IReadOnlyList<ReportCategoryRow> ByCategory(
        IReadOnlyCollection<ReportRating> ratings, IReadOnlyCollection<ReportRating> previous, IReadOnlyDictionary<Guid, string> properties)
    {
        ArgumentNullException.ThrowIfNull(ratings);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(properties);

        var before = VotesOf(previous)
            .GroupBy(v => v.Category, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => OneDecimal(g.Average(v => v.Rating)), StringComparer.Ordinal);
        return VotesOf(ratings)
            .GroupBy(v => v.Category, StringComparer.Ordinal)
            .Select(g =>
            {
                var houses = g
                    .Where(v => properties.ContainsKey(v.PropertyId))
                    .GroupBy(v => v.PropertyId)
                    .Where(h => h.Count() >= MinRatingsPerProperty)
                    .Select(h => (Name: properties[h.Key], Average: h.Average(v => v.Rating)))
                    .OrderByDescending(h => h.Average)
                    .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var differ = houses.Count > 1 && houses[0].Average > houses[^1].Average;
                return new ReportCategoryRow(
                    g.Key,
                    OneDecimal(g.Average(v => v.Rating)),
                    before.TryGetValue(g.Key, out var old) ? old : null,
                    g.Count(),
                    differ ? houses[0].Name : null,
                    differ ? houses[^1].Name : null);
            })
            .OrderByDescending(r => r.RatingCount)
            .ThenBy(r => r.Category, StringComparer.Ordinal)
            .ToList();
    }

    // The clock starts at the first message the guest is still waiting on; an automatic text or the assistant never stops it.
    public static IReadOnlyList<double> ReplyMinutes(IEnumerable<ReportThreadMessage> messages, DateTime fromUtc, DateTime untilUtc)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var minutes = new List<double>();
        foreach (var thread in messages.GroupBy(m => m.ThreadId))
        {
            DateTime? waitingSince = null;
            foreach (var message in thread.OrderBy(m => m.At).ThenBy(m => m.Author))
            {
                switch (message.Author)
                {
                    case ReportMessageAuthor.Guest:
                        waitingSince ??= message.At;
                        break;

                    case ReportMessageAuthor.Person when waitingSince is { } asked:
                        if (asked >= fromUtc && asked < untilUtc)
                            minutes.Add((message.At - asked).TotalMinutes);
                        waitingSince = null;
                        break;
                }
            }
        }

        return minutes;
    }

    public static int? MedianReplyMinutes(IReadOnlyCollection<double> minutes) =>
        ReportMath.Median(minutes) is { } median ? (int)Math.Round(median, MidpointRounding.AwayFromZero) : null;

    public static decimal? ReturningRate(IReadOnlyCollection<ReportGuestStays> guests)
    {
        ArgumentNullException.ThrowIfNull(guests);
        return ReportMath.Ratio(guests.Count(g => g.StaysUntilPeriodEnd >= 2), guests.Count);
    }

    // Shares only, never a head count. A country under the threshold goes to the others, and the others take in the smallest country shown
    // until they are not small enough to point at someone themselves.
    public static IReadOnlyList<ReportOriginShare> OriginsOf(IReadOnlyDictionary<string, int> peopleByCountry, int withoutCountry = 0)
    {
        ArgumentNullException.ThrowIfNull(peopleByCountry);

        var total = peopleByCountry.Values.Sum() + withoutCountry;
        if (total < MinOriginGroup)
            return [];

        var shown = peopleByCountry
            .Where(c => c.Value >= MinOriginGroup)
            .OrderByDescending(c => c.Value)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .Take(MaxOriginCountries)
            .ToList();
        var others = total - shown.Sum(c => c.Value);
        while (others is > 0 and < MinOriginGroup && shown.Count > 0)
        {
            others += shown[^1].Value;
            shown.RemoveAt(shown.Count - 1);
        }

        var shares = shown.Select(c => new ReportOriginShare(c.Key, WholePercent(c.Value, total))).ToList();
        if (others > 0)
            shares.Add(new ReportOriginShare(null, 1m - shares.Sum(s => s.Share)));

        return shares;
    }

    public static ReportUnansweredReviews UnansweredOf(IReadOnlyCollection<DateOnly> publishedOn, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(publishedOn);
        return new ReportUnansweredReviews(publishedOn.Count, publishedOn.Count == 0 ? null : Math.Max(0, today.DayNumber - publishedOn.Min().DayNumber));
    }

    private static decimal WholePercent(int part, int total) => Math.Round((decimal)part / total, 2, MidpointRounding.AwayFromZero);

    private static decimal OneDecimal(decimal value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);

    private static IEnumerable<(Guid PropertyId, string Category, decimal Rating)> VotesOf(IEnumerable<ReportRating> ratings) =>
        ratings.SelectMany(r => r.Categories.Select(c => (r.PropertyId, c.Category.Trim().ToLowerInvariant(), c.Rating)));
}
