using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Regulatory.Services;

public sealed class ComplianceReviewFollowUpService(
    AppDbContext db,
    IComplianceStatusService status,
    IComplianceActivityFeeder feeder,
    IInternalActivityService activities,
    IComplianceArchiveService archive,
    AlloggiatiReceiptReader receipts,
    ILogger<ComplianceReviewFollowUpService> logger) : IComplianceReviewFollowUp
{
    // What the cockpit already says about these stays, with the same words: a second activity would only repeat it.
    private static readonly HashSet<string> SaidByCockpit = new(StringComparer.Ordinal)
    {
        ComplianceReviewCodes.NotSent, ComplianceReviewCodes.Refused, ComplianceReviewCodes.PartlyAccepted, ComplianceReviewCodes.NoAnswer, ComplianceReviewCodes.Sending,
        ComplianceReviewCodes.ReceiptByHand, ComplianceReviewCodes.CredentialsRefused, LedgerCodes.ReceiptMissing, ComplianceReviewCodes.IstatMissing,
    };

    private static readonly string[] OwnTypes = [nameof(ActivityType.ReceiptToCheck), nameof(ActivityType.IstatToCheck)];

    private static readonly ActivityAction?[] CockpitActions =
        [ActivityAction.UploadAlloggiatiProof, ActivityAction.SendAlloggiatiManually, ActivityAction.RenewPoliceCredentials, ActivityAction.UploadIstatProof];

    private sealed record Todo(Guid Id, string Type, ActivityAction? Action, string EntityType, Guid EntityId, string? StaffUserId)
    {
        public bool IsOwn => OwnTypes.Contains(Type);
    }

    public async Task<IReadOnlyList<ReceiptToFile>> ToFileAsync(Guid orgId, ComplianceReview review, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(review);

        // A receipt in the archive speaks for every stay of that house and arrival: one of them in doubt keeps it out for all.
        var ready = review.Arrivals.GroupBy(a => (a.PropertyId, a.Arrival))
            .Where(g => g.All(a => a is { State: ComplianceReviewState.Proven, Code: ComplianceReviewCodes.Matched, AccountKey: not null }) && g.Any(a => !a.ProofFiled))
            .ToList();
        if (ready.Count == 0)
            return [];

        var green = await status.GetStaysAReceiptTurnsGreenAsync(orgId, ready.SelectMany(g => g).Select(a => a.BookingId).ToList(), ct);
        var ids = ready.Select(g => g.Key.PropertyId).Distinct().ToList();
        var standing = (await db.Properties.AsNoTracking().Where(p => p.OrgId == orgId && ids.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct)).ToHashSet();
        return ready
            .Where(g => standing.Contains(g.Key.PropertyId) && g.All(a => green.Contains(a.BookingId)))
            .Select(g => (
                Account: g.First().AccountKey!.Value,
                g.Key.Arrival,
                g.Key.PropertyId,
                Days: g.SelectMany(a => a.ReceiptDay is { } day ? [day] : new[] { a.Arrival, a.Arrival.AddDays(1) }).Distinct().Order().ToList(),
                Bookings: g.Select(a => a.BookingId).ToList()))
            .GroupBy(f => (f.Account, f.Arrival, Days: string.Join(',', f.Days.Select(d => d.DayNumber))))
            .SelectMany(same => same.OrderBy(f => f.PropertyId).Chunk(ComplianceArchiveLimits.MaxCoveredProperties))
            .Select(some => new ReceiptToFile(
                some[0].Account, some[0].Arrival, some[0].Days, some.Select(f => f.PropertyId).ToList(), some.SelectMany(f => f.Bookings).ToList()))
            .OrderBy(f => f.Arrival)
            .ToList();
    }

    public async Task<int> FileAsync(Guid orgId, string userId, IReadOnlyList<ReceiptToFile> toFile, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(toFile);

        var filed = 0;
        foreach (var ofAccount in toFile.GroupBy(f => f.AccountKey))
        {
            await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
                db, PostgresAdvisoryLocks.Scope.AlloggiatiAccountReceipts, $"{orgId:N}:{ofAccount.Key:N}", ct);
            if (turn is null)
                throw new TimeoutException("The receipts of this police account are being downloaded.");

            foreach (var item in ofAccount)
                filed += await FileAsync(orgId, userId, item, ct);
        }

        return filed;
    }

    private async Task<int> FileAsync(Guid orgId, string userId, ReceiptToFile item, CancellationToken ct)
    {
        var already = (await ManualProofCoverage.ReadAsync(db, orgId, item.PropertyIds, item.Arrival, item.Arrival, ct))
            .Where(p => p.Kind == ManualProofKind.AlloggiatiReceipt).ToList();
        // Two receipts are filed one after the other: after a stop in the middle only the second is missing.
        var properties = item.PropertyIds.Where(id => already.Count(p => p.PropertyId == id) < item.ReceiptDays.Count).ToList();
        if (properties.Count == 0)
            return 0;

        var days = item.ReceiptDays.Select(day => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToList();
        var rows = await db.AlloggiatiReceipts.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.AccountKey == item.AccountKey && r.Mode == AlloggiatiMode.Live && days.Contains(r.ReceiptDate))
            .OrderBy(r => r.ReceiptDate)
            .ToListAsync(ct);
        var skip = already.Where(p => properties.Contains(p.PropertyId)).GroupBy(p => p.PropertyId).Select(g => g.Count()).DefaultIfEmpty(0).Min();
        foreach (var row in rows.Skip(skip))
        {
            if (await receipts.BytesAsync(row, ct) is not { } pdf)
            {
                logger.LogWarning("The Alloggiati receipt {ReceiptId} of org {OrgId} is not the file that was downloaded: it was not filed", row.Id, orgId);
                return 0;
            }

            using var content = new MemoryStream(pdf, writable: false);
            await archive.UploadProofAsync(
                new HostScope(orgId),
                new UploadComplianceProofRequest(properties[0], ManualProofKind.AlloggiatiReceipt, item.Arrival, userId, properties.Skip(1).ToList()),
                content, ct);
        }

        return rows.Count > 0 ? 1 : 0;
    }

    public async Task<ReviewFollowUp> RaiseAsync(Guid orgId, string responsibleUserId, ComplianceReview review, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(responsibleUserId);
        ArgumentNullException.ThrowIfNull(review);

        var everything = new HostScope(orgId);
        var cockpit = await status.EvaluateAsync(everything, ct);
        await feeder.FeedAsync(everything, cockpit, ct);

        var culture = ComplianceReviewTexts.CultureOf(await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLanguage).FirstOrDefaultAsync(ct));
        var open = await OpenAsync(orgId, review, ct);
        var closed = await CloseSolvedAsync(orgId, review, open, ct);
        open = open.Where(todo => !closed.Contains(todo.Id)).ToList();

        // The cockpit raises a limited number at a time: the ones it left behind are raised here as it would have done, so the next time it finds them.
        var raised = 0;
        var wanted = review.Problems.Where(p => SaidByCockpit.Contains(p.Code)).ToList();
        foreach (var item in cockpit.Items.Where(i => i.Verdict.NeedsAttention && wanted.Any(p => IsAbout(p, i))))
        {
            if (ComplianceActivityFeeder.RequestFor(item) is not { } request || open.Any(t => IsSame(t, request)))
                continue;

            open.Add(new Todo(await activities.CreateAsync(request, ct), request.Type.ToString(), request.Action, request.EntityType, request.EntityId, null));
            raised++;
        }

        var held = new HashSet<Guid>();
        foreach (var problem in review.Problems)
        {
            var of = HoldersOf(problem, review, open);
            if (of.Count == 0)
            {
                var request = RequestFor(problem, review, responsibleUserId, culture);
                var id = await activities.CreateAsync(request, ct);
                of = [new Todo(id, request.Type.ToString(), request.Action, request.EntityType, request.EntityId, responsibleUserId)];
                open.AddRange(of);
                raised++;
            }
            else if (problem.IsExpiring(review.Today) && of.FirstOrDefault(t => t.IsOwn) is { } own)
            {
                await activities.RaiseUrgencyAsync(own.Id, ActivityUrgency.High, DeadlineOf(problem), ComplianceReviewTexts.Of(problem, review.Today, culture), ct);
            }

            held.UnionWith(of.Where(t => t.StaffUserId is null).Select(t => t.Id));
        }

        var assigned = await activities.AssignAsync(orgId, held, responsibleUserId, ct);
        return new ReviewFollowUp(review.Problems.Count, raised, assigned, closed.Count);
    }

    public async Task<int> CountUnassignedAsync(Guid orgId, ComplianceReview review, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Problems.Count == 0)
            return 0;

        var open = await OpenAsync(orgId, review, ct);
        return review.Problems.Count(problem => HoldersOf(problem, review, open) is var of && (of.Count == 0 || of.Any(t => t.StaffUserId is null)));
    }

    private async Task<List<Todo>> OpenAsync(Guid orgId, ComplianceReview review, CancellationToken ct)
    {
        var bookings = review.Arrivals.Select(a => a.BookingId).ToList();
        var properties = review.Arrivals.Select(a => a.PropertyId).Concat(review.IstatMonths.Select(m => m.PropertyId)).Distinct().ToList();
        return await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == orgId && a.Action != null && a.CompletedAt == null && a.EntityId != null && a.EntityType != null)
            .Where(a => OwnTypes.Contains(a.ActivityType)
                        || (CockpitActions.Contains(a.Action) && (bookings.Contains(a.EntityId!.Value) || properties.Contains(a.EntityId.Value))))
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new Todo(a.Id, a.ActivityType, a.Action, a.EntityType!, a.EntityId!.Value, a.StaffUserId))
            .ToListAsync(ct);
    }

    /// <summary>The activities that already say this problem: ours on any of its stays, or the ones of the cockpit when they cover all of them.</summary>
    private static List<Todo> HoldersOf(ReviewProblem problem, ComplianceReview review, IReadOnlyList<Todo> open)
    {
        if (problem.IsIstat)
        {
            var period = PeriodOf(problem);
            return open.Where(t => t.EntityId == problem.PropertyId && t.EntityType == period
                                   && (t.Type == nameof(ActivityType.IstatToCheck) || (SaidByCockpit.Contains(problem.Code) && t.Action == ActivityAction.UploadIstatProof))).Take(1).ToList();
        }

        var own = open.Where(t => t.Type == nameof(ActivityType.ReceiptToCheck) && problem.BookingIds.Contains(t.EntityId)).Take(1).ToList();
        if (own.Count > 0 || !SaidByCockpit.Contains(problem.Code))
            return own;

        if (problem.Code == ComplianceReviewCodes.CredentialsRefused)
        {
            var account = review.Arrivals.First(a => a.BookingId == problem.BookingIds[0]).AccountKey;
            var houses = review.Arrivals.Where(a => a.AccountKey == account).Select(a => a.PropertyId).ToHashSet();
            return open.Where(t => t.Action == ActivityAction.RenewPoliceCredentials && houses.Contains(t.EntityId)).Take(1).ToList();
        }

        var ofCockpit = open.Where(t => t.EntityType == InternalActivity.BookingEntityType && problem.BookingIds.Contains(t.EntityId)).ToList();
        return problem.BookingIds.All(id => ofCockpit.Any(t => t.EntityId == id)) ? ofCockpit : [];
    }

    /// <summary>Closed when its stay or its month is proven or owes nothing any more; what only waits keeps it, so it does not come and go.</summary>
    private async Task<HashSet<Guid>> CloseSolvedAsync(Guid orgId, ComplianceReview review, IReadOnlyList<Todo> open, CancellationToken ct)
    {
        var proven = review.Arrivals.Where(a => a.State == ComplianceReviewState.Proven).Select(a => a.BookingId).ToHashSet();
        var current = new DateOnly(review.Today.Year, review.Today.Month, 1);
        var months = review.IstatMonths
            .Where(m => m.State == ComplianceReviewState.Proven || m.Code == ComplianceReviewCodes.IstatElsewhere || (m.State == ComplianceReviewState.Waiting && m.Month >= current))
            .Select(m => (m.PropertyId, PeriodOf(m.Month))).ToHashSet();
        var ofStays = open.Where(t => t.Type == nameof(ActivityType.ReceiptToCheck)).ToList();
        var ids = ofStays.Select(t => t.EntityId).ToList();
        var owing = (await db.Bookings.AsNoTracking()
                .Where(b => b.OrgId == orgId && ids.Contains(b.Id) && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
                .Select(b => b.Id).ToListAsync(ct)).ToHashSet();

        var closed = ofStays.Where(t => proven.Contains(t.EntityId) || !owing.Contains(t.EntityId))
            .Concat(open.Where(t => t.Type == nameof(ActivityType.IstatToCheck) && months.Contains((t.EntityId, t.EntityType))))
            .Select(t => t.Id).ToHashSet();
        foreach (var id in closed)
            await activities.CloseAsync(id, InternalActivity.ClosedBySystem, ct);
        return closed;
    }

    private static CreateTodoRequest RequestFor(ReviewProblem problem, ComplianceReview review, string userId, CultureInfo culture)
    {
        // Always the same stay for the same problem: the first to arrive.
        var stay = problem.IsIstat
            ? null
            : review.Arrivals.Where(a => problem.BookingIds.Contains(a.BookingId)).OrderBy(a => a.Arrival).ThenBy(a => a.BookingId).First();
        return new CreateTodoRequest
        {
            Type = problem.IsIstat ? ActivityType.IstatToCheck : ActivityType.ReceiptToCheck,
            Action = problem.IsIstat ? ActivityAction.CheckIstat : ActivityAction.ReviewBooking,
            EntityType = problem.IsIstat ? PeriodOf(problem) : InternalActivity.BookingEntityType,
            EntityId = stay?.BookingId ?? problem.PropertyId,
            PropertyId = stay?.PropertyId ?? problem.PropertyId,
            Urgency = problem.IsExpiring(review.Today) || problem.DueAt <= review.ReadAt.AddDays(1) ? ActivityUrgency.High : ActivityUrgency.Medium,
            Deadline = DeadlineOf(problem),
            Reason = ComplianceReviewTexts.Of(problem, review.Today, culture),
            ForUserId = userId,
        };
    }

    private static DateTime? DeadlineOf(ReviewProblem problem) => problem.LastDay?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) ?? problem.DueAt;

    private static bool IsAbout(ReviewProblem problem, ComplianceStatusItem item) => item.Kind switch
    {
        ComplianceItemKind.Alloggiati => item.BookingId is { } booking && problem.BookingIds.Contains(booking),
        ComplianceItemKind.Istat => problem.IsIstat && item.PropertyId == problem.PropertyId && item.Period == ComplianceLightRules.PeriodKey(problem.Day),
        _ => false,
    };

    private static bool IsSame(Todo todo, CreateTodoRequest request) =>
        todo.Action == request.Action && todo.EntityType == request.EntityType && todo.EntityId == request.EntityId;

    private static string PeriodOf(ReviewProblem problem) => PeriodOf(problem.Day);

    private static string PeriodOf(DateOnly month) => ComplianceActivityFeeder.PeriodEntityTypePrefix + ComplianceLightRules.PeriodKey(month);
}
