using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Regulatory.External;
using Casazen.Infrastructure.Ross1000;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Regulatory.Services;

public sealed class ComplianceReviewService(
    AppDbContext db,
    IComplianceStatusService status,
    IPropertySenderStore senders,
    AlloggiatiReceiptReader receipts,
    IFeatureFlags featureFlags,
    IConfiguration configuration,
    TimeProvider clock) : IComplianceReview
{
    // What is due before the next evening has to be said this evening.
    private static readonly TimeSpan NextEvening = TimeSpan.FromHours(24);

    private sealed record StayRow(Guid Id, Guid PropertyId, DateTime CheckInDate, int NumberOfGuests, DateTime CreatedAt, string? Timezone);

    private sealed record AttemptRow(Guid BookingId, Guid AccountKey, AlloggiatiAttemptStatus Status, int GuestCount, DateTime ReservedAt);

    private sealed record Account(Guid Key, bool Refused);

    private sealed record Stay(StayRow Row, DateOnly Arrival, Guid? AccountKey, LedgerSend Send, DateOnly? SentOn, int Guests, bool GuestsIncomplete, bool Filed, ComplianceStatusItem Item);

    public async Task<ComplianceReview> ReadAsync(Guid orgId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var today = clock.TodayInRomeAsDateOnly();
        var firstArrival = today.AddDays(-AlloggiatiAccountReceipts.PortalDays);
        var lastMonth = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var from = lastMonth < firstArrival ? lastMonth : firstArrival.AddDays(-1);

        // The reading of a report: nothing outside CasaZen is asked, and a house deleted since keeps its stays.
        var evaluated = await status.EvaluateAsync(new HostScope(orgId), new ComplianceStatusWindow(from, today), ct);
        var accounts = await AccountsAsync(orgId, ct);
        var stays = await StaysAsync(orgId, evaluated.Items.Where(i => i.Kind == ComplianceItemKind.Alloggiati), firstArrival, now, accounts, ct);

        var arrivals = new List<ReviewedArrival>();
        var problems = new List<ReviewProblem>();
        var reviewed = new List<ReviewedAccount>();
        foreach (var ofAccount in stays.GroupBy(s => s.AccountKey))
        {
            var list = ofAccount.OrderBy(s => s.Arrival).ThenBy(s => s.Row.Id).ToList();
            var account = ofAccount.Key is { } key ? accounts.Values.FirstOrDefault(a => a.Key == key) ?? new Account(key, Refused: false) : null;
            var archived = account is null ? [] : await ReceiptsAsync(orgId, account.Key, firstArrival, ct);
            var result = account is null ? null : AlloggiatiLedger.Settle(list.Select(s => LedgerStayOf(s, firstArrival)).ToList(), day => archived.GetValueOrDefault(day), today);
            var inWindow = list.Where(s => s.Arrival >= firstArrival).ToList();
            var judged = inWindow.ToDictionary(s => s.Row.Id, s => Judge(s, account, result, now, today));

            arrivals.AddRange(inWindow.Select(s => judged[s.Row.Id]));
            problems.AddRange(ProblemsOf(inWindow, judged, result));
            if (account is not null)
                reviewed.Add(new ReviewedAccount(account.Key, account.Refused, Wanted(inWindow, judged, archived.Keys.ToHashSet(), firstArrival, today)));
        }

        var months = await IstatMonthsAsync(orgId, evaluated.Items, lastMonth, today, now, ct);
        problems.AddRange(months.Where(m => m.State == ComplianceReviewState.ToCheck)
            .Select(m => new ReviewProblem(m.Code, m.PropertyId, m.Month, null, null, [], null, m.DueAt, m.Days.Count)));
        return new ComplianceReview(now, today, arrivals, months, problems, reviewed);
    }

    private async Task<IReadOnlyDictionary<Guid, Account>> AccountsAsync(Guid orgId, CancellationToken ct)
    {
        var rows = await db.PropertyQuesturaCredentials.AsNoTracking()
            .Where(c => c.OrgId == orgId)
            .Select(c => new { c.PropertyId, c.AccountKey, c.UpdatedAt, c.LastVerificationOk })
            .ToListAsync(ct);
        var refused = rows.GroupBy(c => c.AccountKey).Where(g => g.MaxBy(c => c.UpdatedAt)!.LastVerificationOk == false).Select(g => g.Key).ToHashSet();
        return rows.GroupBy(c => c.PropertyId).ToDictionary(g => g.Key, g => new Account(g.First().AccountKey, refused.Contains(g.First().AccountKey)));
    }

    private async Task<List<Stay>> StaysAsync(
        Guid orgId, IEnumerable<ComplianceStatusItem> items, DateOnly firstArrival, DateTime now, IReadOnlyDictionary<Guid, Account> accounts, CancellationToken ct)
    {
        var itemOf = items.Where(i => i.BookingId is not null).DistinctBy(i => i.BookingId).ToDictionary(i => i.BookingId!.Value);
        var ids = itemOf.Keys.ToList();
        var since = firstArrival.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var rows = await db.Bookings.AsNoTracking().IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(b => b.OrgId == orgId && ids.Contains(b.Id) && b.CheckInDate >= since)
            .Select(b => new StayRow(b.Id, b.PropertyId, b.CheckInDate, b.NumberOfGuests, b.CreatedAt, b.Property.Timezone))
            .ToListAsync(ct);

        ids = rows.Select(r => r.Id).ToList();
        var registered = await db.StayGuests.AsNoTracking().Where(g => ids.Contains(g.BookingId))
            .GroupBy(g => g.BookingId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var entrusted = (await db.StayGuestOctorateLinks.AsNoTracking().Where(l => ids.Contains(l.BookingId)).Select(l => l.BookingId).Distinct().ToListAsync(ct)).ToHashSet();
        var attempts = (await db.AlloggiatiSendAttempts.AsNoTracking()
                .Where(a => a.OrgId == orgId && ids.Contains(a.BookingId) && a.Mode == AlloggiatiMode.Live
                            && (a.Status == AlloggiatiAttemptStatus.Accepted || a.Status == AlloggiatiAttemptStatus.PartiallyAccepted))
                .Select(a => new AttemptRow(a.BookingId, a.AccountKey, a.Status, a.GuestCount, a.ReservedAt))
                .ToListAsync(ct))
            .GroupBy(a => a.BookingId).ToDictionary(g => g.Key, g => g.MaxBy(a => a.ReservedAt)!);
        var properties = rows.Select(r => r.PropertyId).Distinct().ToList();
        var filed = (await ManualProofCoverage.ReadAsync(db, orgId, properties, firstArrival, null, ct))
            .Where(p => p.Kind == ManualProofKind.AlloggiatiReceipt)
            .ToLookup(p => (p.PropertyId, p.Day), p => p.UploadedAt);

        var stays = new List<Stay>();
        foreach (var row in rows)
        {
            var arrival = DateOnly.FromDateTime(row.CheckInDate);
            if (arrival > DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, RomeCalendar.ZoneOf(row.Timezone))))
                continue;

            var item = itemOf[row.Id];
            var send = SendOf(item.Verdict.Reason);
            var attempt = attempts.GetValueOrDefault(row.Id);
            var known = registered.GetValueOrDefault(row.Id);
            // What CasaZen or the channel manager sent is what is written here; what a person typed on the portal is only known by the number of the booking.
            var writtenHere = attempt is not null || entrusted.Contains(row.Id);
            var guests = send == LedgerSend.Sent && attempt is not null ? attempt.GuestCount : writtenHere && known > 0 ? known : Math.Max(known, row.NumberOfGuests);
            stays.Add(new Stay(
                row,
                arrival,
                attempt?.AccountKey ?? accounts.GetValueOrDefault(row.PropertyId)?.Key,
                send,
                send == LedgerSend.Sent && attempt is not null ? RomeCalendar.DateInRome(attempt.ReservedAt) : null,
                Math.Max(guests, 1),
                writtenHere && guests < row.NumberOfGuests,
                // A receipt filed before the booking was entered says nothing of it.
                filed[(row.PropertyId, arrival)].Any(at => at >= row.CreatedAt),
                item));
        }

        return stays;
    }

    private async Task<Dictionary<DateOnly, AlloggiatiReceiptReading>> ReceiptsAsync(Guid orgId, Guid account, DateOnly from, CancellationToken ct)
    {
        var since = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var rows = await db.AlloggiatiReceipts.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.AccountKey == account && r.Mode == AlloggiatiMode.Live && r.ReceiptDate >= since)
            .ToListAsync(ct);
        var readings = new Dictionary<DateOnly, AlloggiatiReceiptReading>();
        foreach (var row in rows)
            readings[DateOnly.FromDateTime(row.ReceiptDate)] = await receipts.ReadAsync(row, ct);
        return readings;
    }

    private static LedgerSend SendOf(string reason) => reason switch
    {
        ComplianceReasonCodes.ReceiptArchived or ComplianceReasonCodes.AwaitingReceipt or ComplianceReasonCodes.ReceiptMissing
            or ComplianceReasonCodes.ReceiptOfDayArchived or ComplianceReasonCodes.EntrustedToChannelManager => LedgerSend.Sent,
        ComplianceReasonCodes.AlloggiatiSending or ComplianceReasonCodes.ExternalVerificationRequired or ComplianceReasonCodes.AlloggiatiIncomplete => LedgerSend.Uncertain,
        _ => LedgerSend.NotDeclared,
    };

    // The receipts of before the window cannot be had any more: their stays may only explain what is too much on its first day.
    private static LedgerStay LedgerStayOf(Stay stay, DateOnly firstArrival) =>
        new(stay.Row.Id, stay.Arrival, stay.Guests, stay.Arrival < firstArrival ? LedgerSend.NotDeclared : stay.Send, stay.SentOn);

    private static ReviewedArrival Judge(Stay stay, Account? account, LedgerResult? ledger, DateTime now, DateOnly today)
    {
        var matched = ledger is not null && ledger.Matched.TryGetValue(stay.Row.Id, out var on) ? (Is: true, On: on) : (Is: false, On: null);
        var (state, code) = Verdict();
        return new ReviewedArrival(
            stay.Row.Id, stay.Row.PropertyId, stay.AccountKey, stay.Arrival, stay.Guests, state, code, matched.On,
            stay.Arrival.AddDays(AlloggiatiAccountReceipts.PortalDays), stay.Item.DueAt, stay.Filed || stay.Item.Verdict.Light == ComplianceLight.Green);

        (ComplianceReviewState, string) Verdict()
        {
            switch (stay.Item.Verdict.Reason)
            {
                case ComplianceReasonCodes.AlloggiatiFailed:
                    return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.Refused);
                case ComplianceReasonCodes.AlloggiatiIncomplete:
                    return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.PartlyAccepted);
            }

            if (stay.Filed && stay.Send != LedgerSend.Uncertain)
                return (ComplianceReviewState.Proven, matched.Is ? ComplianceReviewCodes.Matched : ComplianceReviewCodes.FiledByPerson);

            switch (stay.Send)
            {
                case LedgerSend.Uncertain when stay.Item.Verdict.Reason == ComplianceReasonCodes.AlloggiatiSending:
                    return (stay.Arrival < today ? ComplianceReviewState.ToCheck : ComplianceReviewState.Waiting, ComplianceReviewCodes.Sending);
                case LedgerSend.Uncertain:
                    return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.NoAnswer);
                case LedgerSend.NotDeclared when !matched.Is:
                    return stay.Item.DueAt is { } due && due > now + NextEvening
                        ? (ComplianceReviewState.Waiting, ComplianceReviewCodes.NotDueYet)
                        : (ComplianceReviewState.ToCheck, ComplianceReviewCodes.NotSent);
            }

            if (stay.GuestsIncomplete)
                return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.GuestsIncomplete);
            if (matched.Is)
                return (ComplianceReviewState.Proven, ComplianceReviewCodes.Matched);
            if ((stay.SentOn ?? stay.Arrival) >= today || ledger?.Waiting.Contains(stay.Row.Id) == true)
                return (ComplianceReviewState.Waiting, ComplianceReviewCodes.ReceiptTomorrow);
            if (account is null)
                return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.ReceiptByHand);

            var issue = ledger!.Issues.LastOrDefault(i => i.StayIds.Contains(stay.Row.Id))?.Code ?? LedgerCodes.CountDiffers;
            return (ComplianceReviewState.ToCheck, account.Refused && issue == LedgerCodes.ReceiptMissing ? ComplianceReviewCodes.CredentialsRefused : issue);
        }
    }

    private static IEnumerable<ReviewProblem> ProblemsOf(IReadOnlyList<Stay> stays, IReadOnlyDictionary<Guid, ReviewedArrival> judged, LedgerResult? ledger)
    {
        var open = stays.Select(s => judged[s.Row.Id]).Where(a => a.State == ComplianceReviewState.ToCheck).ToList();
        var ofLedger = new HashSet<Guid>();
        foreach (var issue in ledger?.Issues ?? [])
        {
            var touched = open.Where(a => a.Code == issue.Code && issue.StayIds.Contains(a.BookingId) && !ofLedger.Contains(a.BookingId)).ToList();
            if (touched.Count == 0)
                continue;

            ofLedger.UnionWith(touched.Select(a => a.BookingId));
            yield return Problem(issue.Code, issue.Day, issue.Expected, issue.Found, touched);
        }

        // Without the account nothing can be read for any of its houses, and one thing to do is enough for all; every other reason is about its own stay.
        foreach (var group in open.Where(a => !ofLedger.Contains(a.BookingId))
                     .GroupBy(a => a.Code is ComplianceReviewCodes.ReceiptByHand or ComplianceReviewCodes.CredentialsRefused ? a.Code : a.BookingId.ToString()))
            yield return Problem(group.First().Code, group.Min(a => a.Arrival), null, null, group.ToList());
    }

    private static ReviewProblem Problem(string code, DateOnly day, int? expected, int? found, IReadOnlyList<ReviewedArrival> stays) =>
        new(code, stays[0].PropertyId, day, expected, found, stays.Select(a => a.BookingId).ToList(), stays.Min(a => a.KeepUntil), stays.Min(a => a.DueAt));

    private static IReadOnlyList<DateOnly> Wanted(
        IReadOnlyList<Stay> stays, IReadOnlyDictionary<Guid, ReviewedArrival> judged, IReadOnlySet<DateOnly> archived, DateOnly first, DateOnly today) =>
        stays.Where(s => judged[s.Row.Id].State != ComplianceReviewState.Proven)
            .SelectMany(s => s.SentOn is { } sent ? [sent] : AlloggiatiReceiptDays.Of(s.Row.CheckInDate))
            .Where(day => day >= first && day < today && !archived.Contains(day))
            .Distinct().Order().ToList();

    private async Task<IReadOnlyList<ReviewedIstatMonth>> IstatMonthsAsync(
        Guid orgId, IReadOnlyList<ComplianceStatusItem> items, DateOnly from, DateOnly today, DateTime now, CancellationToken ct)
    {
        var open = (await Ross1000OpenDays.ReadAsync(db, orgId, from, today, now, ct)).ToLookup(d => (d.PropertyId, Month: new DateOnly(d.Day.Year, d.Day.Month, 1)));
        var closed = items.Where(i => i.Kind == ComplianceItemKind.Istat && i.Period is not null)
            .ToDictionary(i => (i.PropertyId, Month: DateOnly.ParseExact($"{i.Period}-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        var undated = await UndatedMonthAsync(orgId, items, closed.Keys.Where(k => k.Month == from).Select(k => k.PropertyId).ToHashSet(), from, ct);
        var keys = closed.Keys.Union(undated.Keys.Select(id => (PropertyId: id, Month: from))).Union(open.Select(g => g.Key)).OrderBy(k => k.Month).ThenBy(k => k.PropertyId).ToList();
        if (keys.Count == 0)
            return [];

        var ids = keys.Select(k => k.PropertyId).Distinct().ToList();
        var comuneOf = await db.Properties.AsNoTracking().IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(p => p.OrgId == orgId && ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.ComuneIstatCode, ct);
        var territories = await IstatRegionService.FindForComuniAsync(db, comuneOf.Values, ct);
        var areas = Ross1000Areas.From(configuration);

        return keys.Where(k => comuneOf.ContainsKey(k.PropertyId)).Select(key =>
        {
            var item = closed.GetValueOrDefault(key);
            var days = open[key].ToList();
            var said = key.Month == from ? undated.GetValueOrDefault(key.PropertyId) : null;
            var (state, code) = said is not null && (days.Count == 0 || said == ComplianceReviewCodes.IstatAccepted) ? (StateOf(said), said) : IstatVerdict(item, days, now);
            var comune = comuneOf[key.PropertyId]?.Trim();
            var link = areas.Find(comune, comune is null ? null : territories.GetValueOrDefault(comune)?.RegionIstatCode)?.Status switch
            {
                Ross1000AreaStatus.Verified => IstatLink.Direct,
                Ross1000AreaStatus.ToVerify => IstatLink.ToVerify,
                _ => IstatLink.None,
            };
            return new ReviewedIstatMonth(key.PropertyId, key.Month, state, code, item?.DueAt, link, days.Select(d => d.Day).ToList());
        }).ToList();
    }

    /// <summary>
    /// The houses with stays in the closed month whose region has no known deadline. The cockpit says nothing of them, because a deadline is never guessed: here silence would read as done.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, string>> UndatedMonthAsync(
        Guid orgId, IReadOnlyList<ComplianceStatusItem> items, IReadOnlySet<Guid> dated, DateOnly month, CancellationToken ct)
    {
        var stays = items.Where(i => i.Kind == ComplianceItemKind.Alloggiati && i.BookingId is not null && !dated.Contains(i.PropertyId)).Select(i => i.BookingId!.Value).ToList();
        var (from, to) = (month.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), month.AddMonths(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var houses = (await db.Bookings.AsNoTracking().IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
                .Where(b => b.OrgId == orgId && stays.Contains(b.Id) && b.CheckInDate >= from && b.CheckInDate < to)
                .Select(b => new { b.PropertyId, b.Property.Country, b.Property.ComuneIstatCode }).Distinct().ToListAsync(ct))
            .Where(p => TouristTaxComune.IsItalianCountry(p.Country)).ToList();
        if (houses.Count == 0)
            return new Dictionary<Guid, string>();

        var ids = houses.Select(p => p.PropertyId).ToList();
        var filed = (await ManualProofCoverage.ReadAsync(db, orgId, ids, month, month, ct)).Where(p => p.Kind == ManualProofKind.IstatProof).Select(p => p.PropertyId).ToHashSet();
        var accepted = await ComplianceStatusService.ReadAcceptedIstatMonthsAsync(db, orgId, ids, [month], ct);
        var senderOf = await senders.GetManyForHistoryAsync(ids, ct);
        var territories = await IstatRegionService.FindForComuniAsync(db, houses.Select(p => p.ComuneIstatCode), ct);
        return houses.ToDictionary(p => p.PropertyId, p =>
        {
            if (filed.Contains(p.PropertyId) || accepted.ContainsKey((p.PropertyId, month)))
                return ComplianceReviewCodes.IstatAccepted;

            var coverage = territories.GetValueOrDefault(p.ComuneIstatCode?.Trim() ?? string.Empty)?.Rule?.OctorateCoverage ?? IstatCoverage.Unknown;
            return featureFlags.IsEnabled(FeatureFlags.OctorateConnector)
                   && senderOf.GetValueOrDefault(p.PropertyId) is { Applies: true } sender
                   && IstatRegionResolver.IstatSenderFor(sender.IstatSender, coverage) == ComplianceSenderType.ChannelManager
                ? ComplianceReviewCodes.IstatElsewhere
                : ComplianceReviewCodes.IstatDeadlineUnknown;
        });
    }

    private static ComplianceReviewState StateOf(string istatCode) => istatCode switch
    {
        ComplianceReviewCodes.IstatAccepted => ComplianceReviewState.Proven,
        ComplianceReviewCodes.IstatElsewhere => ComplianceReviewState.Waiting,
        _ => ComplianceReviewState.ToCheck,
    };

    private static (ComplianceReviewState, string) IstatVerdict(ComplianceStatusItem? item, IReadOnlyList<Ross1000OpenDay> days, DateTime now)
    {
        if (item?.Verdict.Light == ComplianceLight.Green)
            return (ComplianceReviewState.Proven, ComplianceReviewCodes.IstatAccepted);

        var states = days.Select(d => d.State).ToHashSet(StringComparer.Ordinal);
        if (states.Contains("credentials_rejected"))
            return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatCredentialsRefused);
        if (states.Contains("rejected"))
            return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatRefused);
        if (states.Contains("partial"))
            return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatPartial);
        if (states.Contains(Ross1000States.ReceiptDiffers))
            return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatReceiptDiffers);
        if (states.Contains(Ross1000States.ReceiptMissing) && !states.Contains("unknown"))
            return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatReceiptMissing);
        if (states.Count > 0)
            return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatNoAnswer);

        if (item?.DueAt is { } due && now + NextEvening >= due)
            return (ComplianceReviewState.ToCheck, ComplianceReviewCodes.IstatMissing);
        return (ComplianceReviewState.Waiting, item?.Verdict.Reason == ComplianceReasonCodes.ExternalVerificationRequired ? ComplianceReviewCodes.IstatElsewhere : ComplianceReviewCodes.IstatOpen);
    }
}
