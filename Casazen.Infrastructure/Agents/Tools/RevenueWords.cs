using System.Globalization;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>
/// The words the questions about the calendar and the discounts put in their facts, in the language of the workspace: a fact is a text already written, and «1 notte» and
/// «2 notti» are not the same word.
/// </summary>
internal sealed class RevenueWords(string? language)
{
    private const int MostPeriods = 6;

    private readonly CultureInfo _numbers = CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en-GB" : "it-IT");

    public static async Task<RevenueWords> OfAsync(AppDbContext db, Guid orgId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return new RevenueWords(await db.Orgs.AsNoTracking().Where(org => org.Id == orgId).Select(org => org.DefaultLanguage).FirstOrDefaultAsync(ct));
    }

    public string Nights(int count) => count == 1 ? Text("RevenueWordNight") : Text("RevenueWordNights", count);

    public string Minimum(IEnumerable<int> nights)
    {
        var all = nights.ToList();
        var (least, most) = (all.Min(), all.Max());
        return least == most ? Text("RevenueWordMinimum", Nights(least)) : Text("RevenueWordMinimumRange", least, most);
    }

    public string Arrivals(bool closed) => Text(closed ? "RevenueWordArrivalsClosed" : "RevenueWordArrivalsOpen");

    public string Departures(bool closed) => Text(closed ? "RevenueWordDeparturesClosed" : "RevenueWordDeparturesOpen");

    public string Discounts(IReadOnlyList<StayDiscountTier> tiers) => tiers.Count == 0
        ? Text("RevenueWordNoDiscount")
        : string.Join(", ", tiers.Select(tier => $"{Nights(tier.MinNights)} −{tier.PercentOff.ToString("0.##", _numbers)}%"));

    /// <summary>The first ones, then how many more there are: a question is read on a phone.</summary>
    public static string Listed(IReadOnlyList<string> periods)
    {
        ArgumentNullException.ThrowIfNull(periods);
        return string.Join("; ", periods.Count > MostPeriods ? periods.Take(MostPeriods).Append($"+{periods.Count - MostPeriods}") : periods);
    }

    public static string Period(string? house, DateOnly from, DateOnly to, string what)
    {
        var nights = from == to ? CalendarProposalFacts.Day(from) : $"{CalendarProposalFacts.Day(from)} – {CalendarProposalFacts.Day(to)}";
        return house is null ? $"{nights}: {what}" : $"{house}, {nights}: {what}";
    }

    private string Text(string key, params object[] values) => string.Format(CultureInfo.InvariantCulture, ManagementAgentTexts.Get(key, language), values);
}
