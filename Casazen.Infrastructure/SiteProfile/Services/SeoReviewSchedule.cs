using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class SeoReviewSchedule(AppDbContext db, ISeoContentRepository repository, ISeoComuneCatalog directory,
    ITouristTaxQuoteService tax, TimeProvider clock)
{
    // Only explicit applicability statements expire the copy. A year in a citation is not a deadline.
    public static DateOnly? Deadline(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = Regex.Replace(html, "<[^>]*>", " ", RegexOptions.NonBacktracking);
        var matches = Regex.Matches(text, @"\b(?:valid[aoie]\s+fino\s+al\s+(\d{2}/\d{2}/20\d{2})|(?:anno\s+di\s+validità|tariffe|valid[aoie]\s+per\s+il|annualità)\s*:?\s*(20\d{2}))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        DateOnly? result = null;
        foreach (Match m in matches)
        {
            if (!DateOnly.TryParseExact(m.Groups[1].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            {
                if (!int.TryParse(m.Groups[2].Value, out var year)) continue;
                end = new DateOnly(year, 12, 31);
            }
            if (result == null || end < result) result = end;
        }
        return result;
    }

    public static string Reason(DateOnly today, DateOnly? end, bool taxPage, IReadOnlyList<TouristTaxRate> rates, DateTime? reviewed)
    {
        if (end < today) return "expired";
        if (taxPage && rates.Count == 0) return "missing";
        if (taxPage && rates.Any(r => !Uri.TryCreate(r.SourceUrl, UriKind.Absolute, out var url) || url.Scheme != "https"
            || r.SourceRetrievedAt == null)) return "source";
        if (end <= today.AddDays(60) || rates.Any(r => r.EffectiveTo is { } stop && RomeCalendar.DateInRome(stop) <= today.AddDays(60)))
            return "due";
        if (reviewed == null || RomeCalendar.DateInRome(reviewed.Value).Year < today.Year) return "annual";
        return "current";
    }

    public async Task<object> ReadAsync(CancellationToken ct)
    {
        var today = clock.TodayInRomeAsDateOnly();
        var pages = await repository.GetPublishedPagesForSitemapAsync(ct);
        var towns = await directory.GetByCodesAsync(pages.Select(p => p.ComuneCode), ct);
        var approvals = await db.SeoContentReviewEvents.AsNoTracking().Where(e => e.Action == SeoReviewAction.Approved)
            .Select(e => new { e.PageId, e.RevisionId, e.OccurredAt, e.ActorUserId }).ToListAsync(ct);
        var history = approvals.ToLookup(e => (e.PageId, e.RevisionId));
        var queue = new List<object>();
        foreach (var page in pages)
        {
            if (!towns.TryGetValue(page.ComuneCode, out var town)) continue;
            var approval = history[(page.Id, page.PublishedRevisionId)].MaxBy(e => e.OccurredAt);
            var end = Deadline(page.PublishedRevision?.BodyHtml);
            var rates = await tax.GetRatesInForceAsync(new TouristTaxComune(town.Code, town.Name), today, ct);
            var reason = Reason(today, end, page.PageType == SeoPageType.TouristTaxCalc, rates, approval?.OccurredAt);
            if (reason == "current") continue;
            queue.Add(new
            {
                page.Id,
                Path = SeoPagePaths.For(town, page.PageType),
                Comune = town.Name,
                reason,
                end,
                Reviewer = approval?.ActorUserId,
                Reviewed = approval?.OccurredAt,
                page.CounselRequired,
                Rates = rates.Select(r => new
                {
                    r.SourceUrl,
                    r.SourceAuthority,
                    r.SourceRetrievedAt,
                    r.EffectiveFrom,
                    r.EffectiveTo,
                    r.SeasonStart,
                    r.SeasonEnd,
                    r.MinimumAge,
                    r.MaxNights,
                    r.AccommodationCategory,
                }),
            });
        }
        return queue;
    }
}
