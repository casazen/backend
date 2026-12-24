using System.Globalization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportGuestsService(AppDbContext db) : IReportGuestsService, IReportRatingsReader
{
    // An answer given later than this is still an answer, only not one worth waiting for in a median.
    private const int ReplyWindowDays = 7;

    private static readonly GuestSupplierOrderState[] SoldStates =
        [GuestSupplierOrderState.Completed, GuestSupplierOrderState.Resolved, GuestSupplierOrderState.Released];

    public async Task<ReportGuestsView> GetAsync(ReportSuiteContext context, bool amountsHidden, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var today = DateOnly.FromDateTime(context.Today);
        var properties = context.Properties.ToDictionary(p => p.Id, p => p.Name);
        var ratingsPeriod = ReportGuestRules.RatingsPeriodOf(ReportPeriod.Of(context.Period), today);
        var ratings = await RatingsInAsync(context, ratingsPeriod, ct);
        var total = await FiguresAsync(context, context.Period, ratings, amountsHidden, ct);

        IReadOnlyList<ReportRating> oldRatings = [];
        ReportGuestFigures? previous = null;
        if (context.Comparison is { } comparison)
        {
            oldRatings = await RatingsInAsync(context, ReportGuestRules.RatingsPeriodOf(ReportPeriod.Of(comparison), today), ct);
            previous = await FiguresAsync(context, comparison, oldRatings, amountsHidden, ct);
        }

        return new ReportGuestsView(
            ratingsPeriod,
            total,
            previous,
            ReportGuestRules.UnansweredOf(await UnansweredAsync(context, ct), today),
            ReportGuestRules.ByProperty(ratings, properties),
            await OriginsAsync(context, ct),
            ReportGuestRules.ByCategory(ratings, oldRatings, properties),
            amountsHidden);
    }

    public async Task<IReadOnlyDictionary<Guid, decimal>> RatingsAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var ratings = await RatingsInAsync(context, ReportPeriod.Of(period), cancellationToken);
        return ReportGuestRules.ByProperty(ratings, context.Properties.ToDictionary(p => p.Id, p => p.Name))
            .ToDictionary(r => r.PropertyId, r => r.Rating);
    }

    private async Task<ReportGuestFigures> FiguresAsync(
        ReportSuiteContext context, HostDashboardPeriod period, IReadOnlyList<ReportRating> ratings, bool amountsHidden, CancellationToken ct)
    {
        var days = ReportPeriod.Of(period);
        var replies = await ReplyMinutesAsync(context, days, ct);
        var checkIns = await CheckInsAsync(context, period, ct);
        var guests = await GuestStaysAsync(context, period, ct);
        return new ReportGuestFigures(
            ReportGuestRules.AverageRating(ratings),
            ratings.Count,
            ReportGuestRules.MedianReplyMinutes(replies),
            replies.Count,
            ReportMath.Ratio(checkIns.Count(c => c.CompletedOnlineBeforeArrival), checkIns.Count),
            checkIns.Count,
            ReportGuestRules.ReturningRate(guests),
            guests.Count,
            amountsHidden ? null : await ExtrasAsync(context, days, ct));
    }

    private async Task<IReadOnlyList<ReportRating>> RatingsInAsync(ReportSuiteContext context, ReportPeriod days, CancellationToken ct)
    {
        var (orgId, ids, from, until) = WindowOf(context, days);
        var channels = await db.OtaReviews.AsNoTracking()
            .Where(r => r.OrgId == orgId && ids.Contains(r.PropertyId) && r.GuestReviewPublished && r.GuestRating != null
                && r.GuestReviewPublishedAt >= from && r.GuestReviewPublishedAt < until)
            .Select(r => new { r.PropertyId, At = r.GuestReviewPublishedAt!.Value, Rating = r.GuestRating!.Value, r.GuestCategoryRatingsJson })
            .ToListAsync(ct);
        var own = await db.Reviews.AsNoTracking()
            .Where(r => r.OrgId == orgId && ids.Contains(r.PropertyId) && r.Status != ReviewStatus.Removed && r.PublishedAt >= from && r.PublishedAt < until)
            .Select(r => new { r.PropertyId, r.PublishedAt, r.Rating })
            .ToListAsync(ct);
        return
        [
            .. channels.Select(r => new ReportRating(
                r.PropertyId,
                RomeCalendar.DateInRome(r.At),
                r.Rating,
                OtaReviewMapper.ReadRatingsJson(r.GuestCategoryRatingsJson).Select(c => new ReportCategoryRating(c.Category, c.Value)).ToList())),
            .. own.Select(r => new ReportRating(r.PropertyId, RomeCalendar.DateInRome(r.PublishedAt), r.Rating, [])),
        ];
    }

    private async Task<IReadOnlyList<DateOnly>> UnansweredAsync(ReportSuiteContext context, CancellationToken ct)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        var channels = await db.OtaReviews.AsNoTracking()
            .Where(r => r.OrgId == orgId && ids.Contains(r.PropertyId) && r.GuestReviewPublished && r.GuestReviewPublishedAt != null
                && (r.HostReplyState == OtaReviewActionState.None || r.HostReplyState == OtaReviewActionState.Error))
            .Select(r => r.GuestReviewPublishedAt!.Value)
            .ToListAsync(ct);
        var own = await db.Reviews.AsNoTracking()
            .Where(r => r.OrgId == orgId && ids.Contains(r.PropertyId) && r.Status != ReviewStatus.Removed && r.HostReply == null)
            .Select(r => r.PublishedAt)
            .ToListAsync(ct);
        return channels.Concat(own).Select(at => RomeCalendar.DateInRome(at)).ToList();
    }

    private async Task<IReadOnlyList<double>> ReplyMinutesAsync(ReportSuiteContext context, ReportPeriod days, CancellationToken ct)
    {
        var (orgId, ids, from, until) = WindowOf(context, days);
        var lastReply = until.AddDays(ReplyWindowDays);
        var channels = await (
            from message in db.OtaMessages.AsNoTracking()
            join thread in db.OtaMessageThreads on message.ThreadId equals thread.Id
            where message.OrgId == orgId && thread.PropertyId != null && ids.Contains(thread.PropertyId.Value)
                && message.SentAt >= @from && message.SentAt < lastReply
                && message.DeliveryState != OtaMessageDeliveryState.Error
            select new { message.ThreadId, At = message.SentAt, Inbound = message.Direction == OtaMessageDirection.Inbound, message.Origin }).ToListAsync(ct);
        var portal = await db.GuestMessages.AsNoTracking()
            .Where(m => m.OrgId == orgId && ids.Contains(m.Thread.PropertyId) && m.CreatedAt >= from && m.CreatedAt < lastReply)
            .Select(m => new { m.ThreadId, At = m.CreatedAt, Inbound = m.Sender == GuestMessageSender.Guest, m.Origin })
            .ToListAsync(ct);
        return ReportGuestRules.ReplyMinutes(
            channels.Concat(portal).Select(m => new ReportThreadMessage(m.ThreadId, m.At, AuthorOf(m.Inbound, m.Origin))), from, until);
    }

    private static ReportMessageAuthor AuthorOf(bool inbound, MessageOrigin origin) =>
        inbound ? ReportMessageAuthor.Guest
        : origin is MessageOrigin.Automation or MessageOrigin.Assistant ? ReportMessageAuthor.Automatic
        : ReportMessageAuthor.Person;

    private async Task<IReadOnlyList<ReportCheckIn>> CheckInsAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken ct)
    {
        var tomorrow = context.Today.AddDays(1);
        var arrivedBy = period.To < tomorrow ? period.To : tomorrow;
        if (arrivedBy <= period.From)
            return [];

        var rows = await db.ReportBookings(context)
            .Where(StayKpiRules.IsConfirmedStay())
            .Where(StayKpiRules.ArrivesBetween(period.From, arrivedBy))
            .Select(b => new
            {
                b.Id,
                b.CheckInDate,
                b.ArrivedAt,
                CompletedAt = db.GuestCheckInSessions
                    .Where(s => s.BookingId == b.Id && s.CompletedAt != null
                        && (s.Status == GuestCheckInSessionStatus.Completo || s.Status == GuestCheckInSessionStatus.AlloggiatiInviato))
                    .Min(s => s.CompletedAt),
            })
            .ToListAsync(ct);
        // Without a recorded arrival the whole day of arrival counts as before it.
        return rows.Select(r => new ReportCheckIn(
            r.Id, r.CompletedAt is { } done && done <= (r.ArrivedAt ?? AlloggiatiTerms.ArrivalDayStartUtc(r.CheckInDate).AddDays(1)))).ToList();
    }

    private async Task<IReadOnlyList<ReportGuestStays>> GuestStaysAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken ct)
    {
        var guests = await db.ReportBookings(context)
            .Where(StayKpiRules.IsConfirmedStay())
            .Where(StayKpiRules.ArrivesBetween(period.From, period.To))
            .Where(b => b.Guest.GuestCrmProfileId != null)
            .Select(b => b.Guest.GuestCrmProfileId!.Value)
            .Distinct()
            .ToListAsync(ct);
        if (guests.Count == 0)
            return [];

        var until = RomeCalendar.StartOfDayUtc(period.To);
        var counts = await db.ReportBookings(context)
            .Where(StayKpiRules.IsConfirmedStay())
            .Where(b => b.CheckInDate < until && b.Guest.GuestCrmProfileId != null && guests.Contains(b.Guest.GuestCrmProfileId.Value))
            .GroupBy(b => b.Guest.GuestCrmProfileId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(ct);
        return counts.Select(c => new ReportGuestStays(c.Key.ToString("N"), c.Count)).ToList();
    }

    private async Task<decimal> ExtrasAsync(ReportSuiteContext context, ReportPeriod days, CancellationToken ct)
    {
        var (orgId, ids, from, until) = WindowOf(context, days);
        var orders = await db.GuestSupplierOrders.AsNoTracking()
            .Where(o => o.HostOrgId == orgId && ids.Contains(o.PropertyId) && SoldStates.Contains(o.State) && o.CompletedAt >= from && o.CompletedAt < until)
            .Select(o => new { o.Currency, Cents = o.SupplierPriceCents + o.CommissionCents - o.RefundCents })
            .ToListAsync(ct);
        var own = await db.GuestHostExtraOrders.AsNoTracking()
            .Where(o => o.OrgId == orgId && (o.Status == GuestHostExtraStatus.Paid || o.Status == GuestHostExtraStatus.Fulfilled)
                && o.PaidAt >= from && o.PaidAt < until
                && db.Bookings.Any(b => b.Id == o.BookingId && ids.Contains(b.PropertyId)))
            .Select(o => new { o.Currency, o.Amount })
            .ToListAsync(ct);
        return ReportMath.Money(
            orders.Where(o => ReportMath.SameCurrency(o.Currency, context.Currency)).Sum(o => Math.Max(0, o.Cents)) / 100m
            + own.Where(o => ReportMath.SameCurrency(o.Currency, context.Currency)).Sum(o => o.Amount));
    }

    // The check-in tables speak alpha-3, the names of the countries on screen ask for alpha-2.
    private static readonly Lazy<Dictionary<string, string>> Alpha2 = new(() =>
        CultureInfo.GetCultures(CultureTypes.SpecificCultures)
            .Select(culture => new RegionInfo(culture.Name))
            .Where(region => region.ThreeLetterISORegionName.Length == 3 && region.TwoLetterISORegionName.Length == 2)
            .GroupBy(region => region.ThreeLetterISORegionName, StringComparer.Ordinal)
            .ToDictionary(regions => regions.Key, regions => regions.First().TwoLetterISORegionName, StringComparer.Ordinal));

    private async Task<IReadOnlyList<ReportOriginShare>> OriginsAsync(ReportSuiteContext context, CancellationToken ct)
    {
        // Counted in the database: no name, document or birth date of a guest is ever read for this figure.
        var groups = await db.ReportBookings(context)
            .Where(StayKpiRules.IsConfirmedStay())
            .Where(StayKpiRules.ArrivesBetween(context.Period.From, context.Period.To))
            .SelectMany(b => b.StayGuests)
            .Where(g => g.AnonymizedAt == null && (g.ResidenceInItaly != null || g.ResidenceCountryCode != null || g.CitizenshipCode != null))
            .GroupBy(g => new
            {
                Italy = g.ResidenceInItaly == true,
                Code = g.ResidenceInItaly == true ? null : g.ResidenceCountryCode ?? g.CitizenshipCode,
                Name = g.ResidenceInItaly == true ? null : g.ResidenceCountryCode != null ? g.ResidenceCountryName : g.CitizenshipName,
            })
            .Select(g => new { g.Key.Italy, g.Key.Code, g.Key.Name, Count = g.Count() })
            .ToListAsync(ct);

        var people = new Dictionary<string, int>(StringComparer.Ordinal);
        var unknown = 0;
        foreach (var group in groups)
        {
            var country = group.Italy ? "ITA" : TicinoCountryCodes.FromCheckIn(group.Code, group.Name);
            if (country is null || !Alpha2.Value.TryGetValue(country, out country))
                unknown += group.Count;
            else
                people[country] = people.GetValueOrDefault(country) + group.Count;
        }

        return ReportGuestRules.OriginsOf(people, unknown);
    }

    private static (Guid OrgId, IReadOnlyList<Guid> Ids, DateTime From, DateTime Until) WindowOf(ReportSuiteContext context, ReportPeriod days) =>
        (context.Scope.OrgId, context.PropertyIds, RomeCalendar.StartOfDayUtc(days.From), RomeCalendar.StartOfDayUtc(days.To.AddDays(1)));
}
