using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Ross1000;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Regulatory.Services;

public sealed partial class IstatMonthService(
    AppDbContext db,
    IComplianceReview reviews,
    Ross1000DayService days,
    IRoss1000DirectRoute route,
    IIstatSite sites,
    IComplianceArchiveService archive,
    IComplianceSendLog sendLog,
    IInternalActivityService activities,
    IConfiguration configuration,
    IHostEnvironment environment,
    TimeProvider clock,
    ILogger<IstatMonthService> logger) : IIstatMonths
{
    private const string Sending = "sending";
    private const string Accepted = "accepted";
    private const string Refused = "rejected";
    private const string Unknown = "unknown";
    private const string CredentialsRefused = "credentials_rejected";

    private sealed record House(Guid Id, string Name, string? Comune, string? Cin, string? RegionalCode);

    private sealed record DayRow(Guid PropertyId, string State, string RecordKeys, DateTime UpdatedAt);

    private sealed record Content(IstatMonthTotals Totals, int StaysToComplete, Ross1000Month? Direct, string Seal);

    public DateOnly LastMonth
    {
        get
        {
            var today = clock.TodayInRomeAsDateOnly();
            return new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        }
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<IstatMonthPlan>> PlanAsync(Guid orgId, DateOnly month, IReadOnlyCollection<Guid>? propertyIds, CancellationToken ct)
    {
        // A month still going has no report. Without PostgreSQL nothing says what already left.
        if (month > LastMonth || propertyIds is { Count: 0 } || !db.Database.IsNpgsql())
            return [];
        if (month < LastMonth)
            return propertyIds is null ? [] : await OverAsync(orgId, month, propertyIds, ct);

        var review = (await reviews.ReadAsync(orgId, ct)).Of(propertyIds);
        var reviewed = review.IstatMonths.Where(m => m.Month == month).ToDictionary(m => m.PropertyId);
        var ids = reviewed.Keys.ToArray();
        var houses = await HousesAsync(orgId, ids, ct);
        var regions = await IstatRegionService.FindForComuniAsync(db, houses.Select(h => h.Comune), ct);
        var rows = (await RowsAsync(orgId, ids, month, ct)).ToLookup(r => r.PropertyId);

        var plans = new List<IstatMonthPlan>();
        foreach (var house in houses)
        {
            var problem = review.Problems.FirstOrDefault(p => p.IsIstat && p.PropertyId == house.Id && p.Day == month);
            plans.Add(await PlanOfAsync(orgId, house, month, reviewed[house.Id], problem, RegionOf(house, regions), [.. rows[house.Id]], ct));
        }

        return plans;
    }

    // Asked for when a yes, or the access to a site, comes after another month ended: that month is no longer sent from here, but silence would read as done.
    private async Task<IReadOnlyList<IstatMonthPlan>> OverAsync(Guid orgId, DateOnly month, IReadOnlyCollection<Guid> propertyIds, CancellationToken ct)
    {
        var ids = propertyIds.ToArray();
        var houses = await HousesAsync(orgId, ids, ct);
        var regions = await IstatRegionService.FindForComuniAsync(db, houses.Select(h => h.Comune), ct);
        var rows = (await RowsAsync(orgId, ids, month, ct)).ToLookup(r => r.PropertyId);
        var proven = (await ManualProofCoverage.ReadAsync(db, orgId, ids, month, month, ct)).Where(p => p.Kind == ManualProofKind.IstatProof).Select(p => p.PropertyId).ToHashSet();
        proven.UnionWith((await ComplianceStatusService.ReadAcceptedIstatMonthsAsync(db, orgId, ids, [month], ct)).Keys.Select(key => key.PropertyId));

        var plans = new List<IstatMonthPlan>();
        foreach (var house in houses)
        {
            var content = await ContentAsync(orgId, house.Id, month, ct);
            var rule = RegionOf(house, regions)?.Rule;
            var code = proven.Contains(house.Id) ? IstatMonthCodes.Proven
                : rows[house.Id].Any(row => row.State != CredentialsRefused) ? IstatMonthCodes.SentToCheck
                : IstatMonthCodes.MonthOver;
            plans.Add(new IstatMonthPlan(house.Id, house.Name, month, code == IstatMonthCodes.Proven ? IstatRoute.None : IstatRoute.Person, code, content.Totals, content.Seal)
            {
                StaysToComplete = content.StaysToComplete,
                Region = rule?.RegionName,
                RegionSite = rule?.PortalUrl,
            });
        }

        return plans;
    }

    private Task<List<House>> HousesAsync(Guid orgId, Guid[] ids, CancellationToken ct) => db.Properties.AsNoTracking().Where(p => p.OrgId == orgId && ids.Contains(p.Id))
        .OrderBy(p => p.Name).ThenBy(p => p.Id)
        .Select(p => new House(p.Id, p.Name, p.ComuneIstatCode, p.CinCode, p.RegionalCode)).ToListAsync(ct);

    private static IstatRegionMatch? RegionOf(House house, IReadOnlyDictionary<string, IstatRegionMatch> regions) =>
        house.Comune?.Trim() is { Length: > 0 } comune ? regions.GetValueOrDefault(comune) : null;

    private async Task<IstatMonthPlan> PlanOfAsync(
        Guid orgId, House house, DateOnly month, ReviewedIstatMonth reviewed, ReviewProblem? problem, IstatRegionMatch? region, IReadOnlyList<DayRow> rows, CancellationToken ct)
    {
        var content = await ContentAsync(orgId, house.Id, month, ct);
        var plan = new IstatMonthPlan(house.Id, house.Name, month, IstatRoute.None, IstatMonthCodes.Proven, content.Totals, content.Seal)
        {
            StaysToComplete = content.StaysToComplete,
            DueAt = reviewed.DueAt,
            Region = region?.Rule?.RegionName,
            RegionSite = region?.Rule?.PortalUrl,
        };
        if (reviewed.State == ComplianceReviewState.Proven)
            return plan;
        if (reviewed.Code == ComplianceReviewCodes.IstatElsewhere)
            return plan with { Code = IstatMonthCodes.SentByOthers };

        var states = rows.Select(StateOf).ToHashSet(StringComparer.Ordinal);
        if (states.Contains(Sending))
            return plan with { Code = IstatMonthCodes.Sending };

        var (directBlock, usualRooms) = await DirectAsync(orgId, house.Id, month, content, rows, ct);
        var site = await sites.CheckAsync(new IstatSiteWork(orgId, null, house.Id, month, content.Totals), region?.RegionIstatCode, ct);
        plan = plan with
        {
            Route = IstatRoute.Person,
            Site = site,
            DirectBlock = directBlock,
            SiteBlock = site.Block ?? (states.Any(state => state != CredentialsRefused) ? IstatBlockCodes.SiteDaysSent : null),
            DaysWithUsualRooms = usualRooms,
        };

        if (states.Overlaps([Refused, "partial", Unknown, Ross1000States.ReceiptDiffers, Ross1000States.ReceiptMissing]))
        {
            return plan with
            {
                Code = IstatMonthCodes.SentToCheck,
                Problem = problem,
                CanReadReceipt = site.CanReadReceipt && !states.Overlaps([Refused, "partial"]),
            };
        }

        if (plan.StaysToComplete > 0)
            return plan with { Code = IstatMonthCodes.DataIncomplete };
        if (plan.DirectBlock is null)
            return plan with { Route = IstatRoute.Direct, Code = IstatMonthCodes.Direct };
        return plan.SiteBlock is null
            ? plan with { Route = IstatRoute.Site, Code = IstatMonthCodes.Site }
            : plan with { Code = IstatMonthCodes.NoRoute, CanReadReceipt = site.CanReadReceipt };
    }

    // A send without an answer for this long is over: the process that made it is gone.
    private string StateOf(DayRow row) => row.State == Sending && row.UpdatedAt < Now - Ross1000OpenDays.SendingFor ? Unknown : row.State;

    private async Task<(string? Block, int UsualRooms)> DirectAsync(Guid orgId, Guid house, DateOnly month, Content content, IReadOnlyList<DayRow> rows, CancellationToken ct)
    {
        switch ((await Ross1000Areas.From(configuration).OfPropertyAsync(db, orgId, house, ct))?.Status)
        {
            case null or Ross1000AreaStatus.NoAddress:
                return (IstatBlockCodes.DirectNone, 0);
            case Ross1000AreaStatus.ToVerify:
                return (IstatBlockCodes.DirectToVerify, 0);
        }

        if (!Ross1000DayService.IsEnabled(configuration, environment))
            return (IstatBlockCodes.DirectOff, 0);
        if (content.Direct is not { Configured: true } read)
            return (IstatBlockCodes.DirectNoCredentials, 0);
        if (await route.EffectiveFromAsync(orgId, house, ct) is not { } first)
            return (IstatBlockCodes.DirectNotActive, 0);
        if (first > month)
            return (IstatBlockCodes.DirectStartedLater, 0);
        if (rows.Any(row => row.State == CredentialsRefused && !(read.CredentialsUpdatedAt > row.UpdatedAt)))
            return (IstatBlockCodes.DirectCredentialsRefused, 0);

        var left = read.Days.Where(day => day.State != Accepted).ToList();
        return left.Any(day => day.Problem is not null || day.Hash is null || day.Capacity is null || day.State == "correction")
            ? (IstatBlockCodes.DirectDataMissing, 0)
            : (null, left.Count(day => !day.CapacityConfirmed));
    }

    // Never how the month stands: a send that stopped half way goes on with the same yes.
    private async Task<Content> ContentAsync(Guid orgId, Guid house, DateOnly month, CancellationToken ct)
    {
        var totals = await days.TotalsAsync(orgId, house, month, ct);
        var verified = await Ross1000Areas.From(configuration).OfPropertyAsync(db, orgId, house, ct) is { Status: Ross1000AreaStatus.Verified };
        var direct = verified ? await days.MonthAsync(orgId, house, month, ct) : null;

        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{house:N}|{month:yyyy-MM}|{totals.StaysToComplete}"));
        foreach (var day in totals.Days)
            text.Append(CultureInfo.InvariantCulture, $"|{day.Arrivals},{day.Departures},{day.Present}");
        foreach (var day in direct?.Days ?? [])
            text.Append('|').Append(day.Hash);
        return new Content(
            new IstatMonthTotals(totals.Days.Sum(d => d.Arrivals), totals.Days.Sum(d => d.Departures), totals.Days.Sum(d => d.Present)),
            totals.StaysToComplete, direct, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))));
    }

    public async Task<IstatMonthOutcome> SendAsync(IstatMonthWork work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (work.Plan.Route is not (IstatRoute.Direct or IstatRoute.Site))
            return Ended(work, work.Plan.Code);

        var content = await ContentAsync(work.OrgId, work.Plan.PropertyId, work.Plan.Month, ct);
        if (content.Seal != work.Plan.Seal)
            return Ended(work, IstatMonthCodes.Changed);
        return work.Plan.Route == IstatRoute.Direct ? await SendDirectAsync(work, content, ct) : await SendOnSiteAsync(work, ct);
    }

    private async Task<IstatMonthOutcome> SendDirectAsync(IstatMonthWork work, Content content, CancellationToken ct)
    {
        foreach (var day in content.Direct!.Days.Where(day => day.State != Accepted))
        {
            string state;
            try
            {
                state = (await days.RunAsync(work.OrgId, work.Plan.PropertyId, day.Day, day.Capacity!, day.Hash, ct)).State;
            }
            catch (Ross1000Problem problem)
            {
                logger.LogWarning("ISTAT {Month} of property {PropertyId}: {Day} was not sent ({Problem})", Period(work), work.Plan.PropertyId, day.Day, problem.Message);
                return Ended(work, problem.Message is "already_processing" or "ross1000_sender_busy" ? IstatMonthCodes.Sending : IstatMonthCodes.Changed);
            }

            if (state != Accepted)
            {
                return Ended(work, state switch
                {
                    Refused => IstatMonthCodes.Refused,
                    "partial" => IstatMonthCodes.PartlyAccepted,
                    CredentialsRefused => IstatMonthCodes.CredentialsRefused,
                    _ => IstatMonthCodes.NoAnswer,
                });
            }
        }

        await LogAsync(work, "ross1000");
        await CloseActivityAsync(work, ct);
        return Ended(work, IstatMonthCodes.Sent);
    }

    // The days of the whole month are taken before the site is opened, and given back only when nothing left for it: whoever comes meanwhile, by any way, finds them taken.
    private async Task<IstatMonthOutcome> SendOnSiteAsync(IstatMonthWork work, CancellationToken ct)
    {
        await using var turn = await TurnAsync(work, ct);
        if (turn is null)
            return Ended(work, IstatMonthCodes.Sending);

        var refused = await RefusedDaysAsync(work, ct);
        if (!await TakeAsync(work, ct))
            return Ended(work, IstatMonthCodes.Changed);

        IstatSiteAnswer answer;
        try
        {
            answer = await sites.SendAsync(WorkOf(work), work.Plan.Site!.PortalKey!, ct);
        }
        catch (Exception error)
        {
            await MarkAsync(work, Unknown);
            logger.LogError("ISTAT {Month} of property {PropertyId}: the site gave no sure answer ({Error}), a person has to look", Period(work), work.Plan.PropertyId, error.GetType().Name);
            if (error is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            return Ended(work, IstatMonthCodes.NoAnswer);
        }

        switch (answer.Result)
        {
            case IstatSiteResult.NotDone:
                await GiveBackAsync(work, refused);
                return Ended(work, IstatMonthCodes.SiteStopped, answer);
            case IstatSiteResult.Refused:
                await MarkAsync(work, Refused);
                return Ended(work, IstatMonthCodes.Refused, answer);
            case IstatSiteResult.Uncertain:
                await MarkAsync(work, Unknown);
                return Ended(work, IstatMonthCodes.NoAnswer, answer);
        }

        // It is there, whatever the receipt says: until it is read, a person has to look at it.
        await MarkAsync(work, Ross1000States.ReceiptMissing);
        if (answer.Result == IstatSiteResult.Sent)
            await LogAsync(work, work.Plan.Site!.PortalKey!);
        return await JudgeAsync(work, answer, answer.Result == IstatSiteResult.Sent ? IstatMonthCodes.Sent : IstatMonthCodes.Proven, ct);
    }

    public async Task<IstatMonthOutcome> FetchReceiptAsync(IstatMonthWork work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (work.Plan is not { CanReadReceipt: true, Site.PortalKey: { } portal })
            return Ended(work, work.Plan.Code);

        await using var turn = await TurnAsync(work, ct);
        if (turn is null)
            return Ended(work, IstatMonthCodes.Sending);

        var answer = await sites.FindReceiptAsync(WorkOf(work), portal, ct);
        return answer.Receipt is null ? Ended(work, IstatMonthCodes.ReceiptNotFound, answer) : await JudgeAsync(work, answer, IstatMonthCodes.Proven, ct);
    }

    private async Task<IstatMonthOutcome> JudgeAsync(IstatMonthWork work, IstatSiteAnswer answer, string proven, CancellationToken ct)
    {
        var ofClient = await db.Properties.AsNoTracking().Where(p => p.OrgId == work.OrgId)
            .Select(p => new { p.Id, House = new IstatReceiptHouse(p.Name, p.CinCode, p.RegionalCode) }).ToListAsync(ct);
        var house = ofClient.Single(p => p.Id == work.Plan.PropertyId).House with { Others = [.. ofClient.Where(p => p.Id != work.Plan.PropertyId).Select(p => p.House)] };
        if (ReadingOf(answer.Receipt, work.Plan.Month, house) is not { } reading)
            return Ended(work, IstatMonthCodes.ReceiptMissing, answer);

        if (!reading.IsOf(work.Plan.Totals))
        {
            // Sent by a person with other numbers: the site has the month all the same, and it must not leave again.
            await TakeAsync(work, ct);
            await MarkAsync(work, Ross1000States.ReceiptDiffers);
            return Ended(work, IstatMonthCodes.ReceiptDiffers, answer);
        }

        try
        {
            using var content = new MemoryStream(answer.Receipt!, writable: false);
            await archive.UploadProofAsync(
                new HostScope(work.OrgId), new UploadComplianceProofRequest(work.Plan.PropertyId, ManualProofKind.IstatProof, work.Plan.Month, work.UserId, null), content, ct);
        }
        catch (DomainException refusal)
        {
            logger.LogWarning("The ISTAT receipt of {Month} for property {PropertyId} was not filed ({Code})", Period(work), work.Plan.PropertyId, refusal.Code);
            return Ended(work, IstatMonthCodes.ReceiptMissing, answer);
        }

        await MarkAsync(work, Accepted);
        await CloseActivityAsync(work, ct);
        return Ended(work, proven, answer);
    }

    private static IstatReceiptReading? ReadingOf(byte[]? receipt, DateOnly month, IstatReceiptHouse house)
    {
        if (receipt is null)
            return null;
        try
        {
            return IstatReceiptText.Read(ReceiptPdf.WordsOf(receipt), month, house);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The file comes from outside: whatever is wrong with it, it proves nothing.
            return null;
        }
    }

    // The same turn as the direct link: one house is sent by one way at a time.
    private async Task<IAsyncDisposable?> TurnAsync(IstatMonthWork work, CancellationToken ct)
    {
        try
        {
            return await PropertyIstatCredentialsService.LockAsync(db, work.Plan.PropertyId, ct);
        }
        catch (Ross1000Problem)
        {
            return null;
        }
    }

    private static DateOnly LastDay(IstatMonthWork work) => work.Plan.Month.AddMonths(1).AddDays(-1);

    private Task<List<DateOnly>> RefusedDaysAsync(IstatMonthWork work, CancellationToken ct) => db.Database.SqlQuery<DateOnly>($"""
        SELECT "Day" AS "Value" FROM "Ross1000Days"
        WHERE "OrgId" = {work.OrgId} AND "PropertyId" = {work.Plan.PropertyId} AND "Day" >= {work.Plan.Month} AND "Day" <= {LastDay(work)} AND "State" = {CredentialsRefused}
        """).ToListAsync(ct);

    private async Task<bool> TakeAsync(IstatMonthWork work, CancellationToken ct)
    {
        var (first, last, now) = (work.Plan.Month, LastDay(work), Now);
        var taken = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Ross1000Days" ("OrgId","PropertyId","Day","Hash","State","RecordKeys","UpdatedAt")
            SELECT {work.OrgId}, {work.Plan.PropertyId}, d::date, {work.Plan.Seal}, {Sending}, {Ross1000States.SentOnSite}, {now}
            FROM generate_series({first}::date, {last}::date, interval '1 day') AS d
            WHERE NOT EXISTS (SELECT 1 FROM "Ross1000Days" WHERE "OrgId" = {work.OrgId} AND "PropertyId" = {work.Plan.PropertyId}
                AND "Day" >= {first} AND "Day" <= {last} AND "State" <> {CredentialsRefused})
            ON CONFLICT ("OrgId","PropertyId","Day") DO UPDATE SET "State" = EXCLUDED."State", "Hash" = EXCLUDED."Hash", "RecordKeys" = EXCLUDED."RecordKeys",
                "Outcomes" = '[]', "Accepted" = 0, "Rejected" = 0, "UpdatedAt" = EXCLUDED."UpdatedAt"
            """, ct);
        return taken == last.Day;
    }

    // Also when the request is over: a month left as «being sent» would say less than what is known.
    private Task<int> MarkAsync(IstatMonthWork work, string state) => db.Database.ExecuteSqlInterpolatedAsync($"""
        UPDATE "Ross1000Days" SET "State" = {state}, "UpdatedAt" = {Now}
        WHERE "OrgId" = {work.OrgId} AND "PropertyId" = {work.Plan.PropertyId} AND "Day" >= {work.Plan.Month} AND "Day" <= {LastDay(work)} AND "RecordKeys" = {Ross1000States.SentOnSite}
        """, CancellationToken.None);

    private async Task GiveBackAsync(IstatMonthWork work, List<DateOnly> refused)
    {
        if (refused.Count > 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Ross1000Days" SET "State" = {CredentialsRefused}, "RecordKeys" = '', "UpdatedAt" = {Now}
                WHERE "OrgId" = {work.OrgId} AND "PropertyId" = {work.Plan.PropertyId} AND "Day" = ANY({refused.ToArray()}) AND "State" = {Sending} AND "RecordKeys" = {Ross1000States.SentOnSite}
                """, CancellationToken.None);
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "Ross1000Days"
            WHERE "OrgId" = {work.OrgId} AND "PropertyId" = {work.Plan.PropertyId} AND "Day" >= {work.Plan.Month} AND "Day" <= {LastDay(work)}
              AND "State" = {Sending} AND "RecordKeys" = {Ross1000States.SentOnSite}
            """, CancellationToken.None);
    }

    private Task<List<DayRow>> RowsAsync(Guid orgId, Guid[] houses, DateOnly month, CancellationToken ct) => db.Database.SqlQuery<DayRow>($"""
        SELECT "PropertyId", "State", "RecordKeys", "UpdatedAt" FROM "Ross1000Days"
        WHERE "OrgId" = {orgId} AND "PropertyId" = ANY({houses}) AND "Day" >= {month} AND "Day" < {month.AddMonths(1)}
        """).ToListAsync(ct);

    private Task LogAsync(IstatMonthWork work, string way) => sendLog.RecordAsync(new ComplianceSendLogEntry
    {
        OrgId = work.OrgId,
        PropertyId = work.Plan.PropertyId,
        Kind = ComplianceSendKind.IstatPeriod,
        Sender = ComplianceSender.CasaZen,
        SentAt = Now,
        ByUserId = work.UserId,
        Reference = $"{way}:{Period(work)}",
    }, CancellationToken.None);

    private static IstatSiteWork WorkOf(IstatMonthWork work) => new(work.OrgId, work.RunId, work.Plan.PropertyId, work.Plan.Month, work.Plan.Totals);

    private static string Period(IstatMonthWork work) => ComplianceLightRules.PeriodKey(work.Plan.Month);

    private static IstatMonthOutcome Ended(IstatMonthWork work, string code, IstatSiteAnswer? answer = null) => new(work.Plan.PropertyId, code)
    {
        SiteReason = answer?.ReasonCode,
        ConnectionId = answer?.ConnectionId,
        Facts = answer?.Facts ?? new Dictionary<string, string>(),
        Receipt = answer?.ReceiptAddress,
    };
}
