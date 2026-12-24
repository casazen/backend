using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Services;

public sealed class WorkLogService(AppDbContext db, TimeProvider clock) : IWorkLogService
{
    private const int CountedDays = 30;

    // The work behind these is read from its own record: counting the closed «To do» as well would count it twice.
    private static readonly string[] ReadElsewhere =
    [
        nameof(ActivityType.CleaningDue), nameof(ActivityType.CleaningDateChanged), nameof(ActivityType.MessageToApprove), nameof(ActivityType.MessageToReply),
        nameof(ActivityType.AlloggiatiDeadline), nameof(ActivityType.IdentityVerification), nameof(ActivityType.OwnerDocumentExpiring),
        nameof(ActivityType.CheckInPending), nameof(ActivityType.CheckInLinkToSend), nameof(ActivityType.CheckInArrivalFollowUp),
        InternalActivity.CleaningActivityType,
    ];

    public async Task<WorkLogSummary> SummaryAsync(HostScope scope, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var today = RomeCalendar.StartOfDayUtc(clock.TodayInRomeAsDateOnly());
        var entries = await ReadAsync(scope, now.AddDays(-CountedDays), now, ct);
        return new WorkLogSummary(
            entries.Count(e => e.At >= today && e.Actor == WorkActor.Person),
            entries.Count(e => e.At >= today && e.Actor == WorkActor.CasaZen),
            entries.Where(e => e.Actor == WorkActor.Person && e.Kind != WorkKind.Other)
                .GroupBy(e => e.Kind)
                .Select(g => new WorkKindCount(g.Key, g.Count()))
                .OrderBy(c => c.Kind)
                .ToList());
    }

    public async Task<IReadOnlyList<WorkLogEntry>> ReadAsync(HostScope scope, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        List<WorkLogEntry> entries =
        [
            .. await AutomationsAsync(scope, fromUtc, toUtc, ct),
            .. await CleaningsAsync(scope, fromUtc, toUtc, ct),
            .. await RepliesAsync(scope, fromUtc, toUtc, ct),
            .. await PoliceReportsAsync(scope, fromUtc, toUtc, ct),
            .. await IdentitiesAsync(scope, fromUtc, toUtc, ct),
            .. await StaysAsync(scope, fromUtc, toUtc, ct),
            .. await OwnerDocumentsAsync(scope, fromUtc, toUtc, ct),
            .. await ActivitiesAsync(scope, fromUtc, toUtc, ct),
        ];
        // The automations come first: a link CasaZen sent leaves the same trace on the stay as one a person sent.
        return entries.DistinctBy(e => e.Key).OrderBy(e => e.At).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
    }

    private async Task<List<WorkLogEntry>> AutomationsAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var properties = db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId).InScope(scope).Select(p => p.Id);
        var orgWide = scope.IsOrgWide;
        var runs = await db.HostAutomationRuns.AsNoTracking()
            .Where(r => r.OrgId == scope.OrgId && r.CompletedAt >= since && r.CompletedAt < until
                && (r.Outcome == HostAutomationOutcome.Sent || r.Outcome == HostAutomationOutcome.Accepted)
                && (orgWide || (r.PropertyId != null && properties.Contains(r.PropertyId.Value))))
            .Select(r => new { r.Kind, r.SubjectId, r.PropertyId, r.RequestedByUserId, At = r.CompletedAt!.Value })
            .ToListAsync(ct);
        return runs.Select(r =>
        {
            var (kind, prefix) = r.Kind switch
            {
                HostAutomationKind.Balances => (WorkKind.Balance, "balance"),
                HostAutomationKind.GuestDocuments => (WorkKind.GuestDocuments, "documents"),
                HostAutomationKind.OwnerDocuments => (WorkKind.OwnerDocument, "owner-asked"),
                _ => (WorkKind.BookingRequest, "request"),
            };
            return new WorkLogEntry($"{prefix}:{r.SubjectId:N}", scope.OrgId, r.PropertyId, kind,
                r.RequestedByUserId is null ? WorkActor.CasaZen : WorkActor.Person, r.RequestedByUserId, r.At);
        }).ToList();
    }

    private async Task<List<WorkLogEntry>> CleaningsAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var requests = await db.ServiceRequests.AsNoTracking()
            .Where(r => r.OrgId == scope.OrgId && r.Category == ServiceCategories.Cleaning && r.Source == ServiceRequestSource.Host && r.CreatedAt >= since && r.CreatedAt < until)
            .InScope(scope)
            .Select(r => new
            {
                r.Id,
                r.GroupId,
                r.PropertyId,
                r.CreatedAt,
                Automatic = db.StayCleanings.Any(c => c.OrgId == r.OrgId && c.ServiceRequestId == r.Id),
            })
            .ToListAsync(ct);
        var staff = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.Action == null && a.ActivityType == InternalActivity.CleaningActivityType
                && a.StaffUserId != null && a.CreatedAt >= since && a.CreatedAt < until)
            .InScope(scope)
            .Select(a => new
            {
                a.Id,
                a.PropertyId,
                a.CreatedAt,
                a.CreatedByUserId,
                Automatic = db.StayCleanings.Any(c => c.OrgId == a.OrgId && c.InternalActivityId == a.Id),
            })
            .ToListAsync(ct);
        // The same job offered to several suppliers is one request of the host.
        return
        [
            .. requests.Select(r => new WorkLogEntry($"cleaning:{r.GroupId ?? r.Id:N}", scope.OrgId, r.PropertyId, WorkKind.Cleaning,
                r.Automatic ? WorkActor.CasaZen : WorkActor.Person, null, r.CreatedAt)),
            .. staff.Select(a => new WorkLogEntry($"cleaning:{a.Id:N}", scope.OrgId, a.PropertyId, WorkKind.Cleaning,
                a.Automatic ? WorkActor.CasaZen : WorkActor.Person, a.Automatic ? null : a.CreatedByUserId, a.CreatedAt)),
        ];
    }

    private async Task<List<WorkLogEntry>> RepliesAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var portals = await (
                from message in db.OtaMessages.AsNoTracking()
                join thread in db.OtaMessageThreads.AsNoTracking().Where(t => t.OrgId == scope.OrgId).InScope(scope) on message.ThreadId equals thread.Id
                where message.OrgId == scope.OrgId && message.Direction == OtaMessageDirection.Outbound && message.SentAt >= since && message.SentAt < until
                    && (message.Origin == MessageOrigin.Person || message.Origin == MessageOrigin.Assistant)
                select new Written(message.ThreadId, thread.PropertyId, message.Origin, message.SentByUserId, message.SentAt))
            .ToListAsync(ct);
        var direct = await (
                from message in db.GuestMessages.AsNoTracking()
                join thread in db.GuestThreads.AsNoTracking().Where(t => t.OrgId == scope.OrgId).InScope(scope) on message.ThreadId equals thread.Id
                where message.OrgId == scope.OrgId && message.Sender == GuestMessageSender.Host && message.CreatedAt >= since && message.CreatedAt < until
                    && (message.Origin == MessageOrigin.Person || message.Origin == MessageOrigin.Assistant)
                select new Written(message.ThreadId, thread.PropertyId, message.Origin, message.AuthorUserId, message.CreatedAt))
            .ToListAsync(ct);
        // Three messages in a row to the same guest are one answer.
        return portals.Concat(direct)
            .GroupBy(m => (m.ThreadId, Day: RomeCalendar.DateInRome(m.At)))
            .Select(g =>
            {
                var person = g.Where(m => m.Origin == MessageOrigin.Person).OrderBy(m => m.At).FirstOrDefault();
                var first = person ?? g.OrderBy(m => m.At).First();
                return new WorkLogEntry($"reply:{g.Key.ThreadId:N}:{g.Key.Day:yyyyMMdd}", scope.OrgId, first.PropertyId, WorkKind.Reply,
                    person is null ? WorkActor.CasaZen : WorkActor.Person, person?.UserId, first.At);
            })
            .ToList();
    }

    private sealed record Written(Guid ThreadId, Guid? PropertyId, MessageOrigin Origin, string? UserId, DateTime At);

    private async Task<List<WorkLogEntry>> PoliceReportsAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var properties = db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId).InScope(scope).Select(p => p.Id);
        var sent = await db.AlloggiatiSendAttempts.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.Status == AlloggiatiAttemptStatus.Accepted && a.CompletedAt >= since && a.CompletedAt < until
                && properties.Contains(a.PropertyId))
            .Select(a => new { a.BookingId, a.PropertyId, a.Trigger, At = a.CompletedAt!.Value })
            .ToListAsync(ct);
        return sent.OrderBy(a => a.At).Select(a => new WorkLogEntry($"police:{a.BookingId:N}", scope.OrgId, a.PropertyId, WorkKind.PoliceReport,
            a.Trigger == AlloggiatiAttemptTriggers.Host ? WorkActor.Person : WorkActor.CasaZen, null, a.At)).ToList();
    }

    private async Task<List<WorkLogEntry>> IdentitiesAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var stays = db.Bookings.AsNoTracking().Where(b => b.OrgId == scope.OrgId).InScope(scope);
        var decided = await (
                from log in db.BiometricVerificationLogs.AsNoTracking()
                join stay in stays on log.BookingId equals stay.Id
                where log.OrgId == scope.OrgId && log.Method == VerificationMethod.Operator && log.CreatedAt >= since && log.CreatedAt < until
                select new { log.BookingId, log.GuestId, stay.PropertyId, log.OperatorUserId, log.CreatedAt })
            .ToListAsync(ct);
        return decided.OrderBy(l => l.CreatedAt).Select(l => new WorkLogEntry(
            $"identity:{l.BookingId:N}:{l.GuestId:N}", scope.OrgId, l.PropertyId, WorkKind.Identity, WorkActor.Person, l.OperatorUserId, l.CreatedAt)).ToList();
    }

    private async Task<List<WorkLogEntry>> StaysAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var stays = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == scope.OrgId)
            .InScope(scope)
            .Where(b => (b.PaymentLinkSentAt >= since && b.PaymentLinkSentAt < until)
                || (b.CheckInManualReminderAt >= since && b.CheckInManualReminderAt < until)
                || (b.GuestEmailVerifiedAt != null
                    && ((b.ConfirmedAt >= since && b.ConfirmedAt < until)
                        || (b.CancellationReason == BookingCancellationReason.OnSiteRequestDeclined && b.CancelledAt >= since && b.CancelledAt < until))))
            .Select(b => new
            {
                b.Id,
                b.PropertyId,
                b.PaymentLinkSentAt,
                b.CheckInManualReminderAt,
                Answered = b.GuestEmailVerifiedAt == null ? null
                    : b.CancellationReason == BookingCancellationReason.OnSiteRequestDeclined ? b.CancelledAt : b.ConfirmedAt,
            })
            .ToListAsync(ct);
        var entries = new List<WorkLogEntry>();
        foreach (var stay in stays)
        {
            Add("balance", WorkKind.Balance, stay.PaymentLinkSentAt);
            Add("documents", WorkKind.GuestDocuments, stay.CheckInManualReminderAt);
            Add("request", WorkKind.BookingRequest, stay.Answered);

            void Add(string prefix, WorkKind kind, DateTime? at)
            {
                if (at is { } done && done >= since && done < until)
                    entries.Add(new WorkLogEntry($"{prefix}:{stay.Id:N}", scope.OrgId, stay.PropertyId, kind, WorkActor.Person, null, done));
            }
        }

        return entries;
    }

    private async Task<List<WorkLogEntry>> OwnerDocumentsAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var properties = db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId).InScope(scope).Select(p => p.Id);
        var orgWide = scope.IsOrgWide;
        var renewed = await (
                from version in db.OwnerDocumentVersions.AsNoTracking()
                join document in db.OwnerDocuments.AsNoTracking() on version.OwnerDocumentId equals document.Id
                where version.OrgId == scope.OrgId && version.VersionNumber > 1 && version.UploadedAt >= since && version.UploadedAt < until
                    && document.Type != OwnerDocumentType.Statement
                    && (orgWide || (document.PropertyId != null && properties.Contains(document.PropertyId.Value)))
                select new { version.Id, document.PropertyId, version.UploadedByUserId, version.UploadedAt })
            .ToListAsync(ct);
        return renewed.Select(v => new WorkLogEntry(
            $"owner-document:{v.Id:N}", scope.OrgId, v.PropertyId, WorkKind.OwnerDocument, WorkActor.Person, v.UploadedByUserId, v.UploadedAt)).ToList();
    }

    private async Task<List<WorkLogEntry>> ActivitiesAsync(HostScope scope, DateTime since, DateTime until, CancellationToken ct)
    {
        var closed = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.CompletedAt >= since && a.CompletedAt < until && !ReadElsewhere.Contains(a.ActivityType)
                && (a.Action == null ? a.Status == InternalActivity.StatusCompleted : a.ClosedBy != null && a.ClosedBy != InternalActivity.ClosedBySystem))
            .InScope(scope)
            .Select(a => new { a.Id, a.PropertyId, a.ClosedBy, a.StaffUserId, a.Action, At = a.CompletedAt!.Value })
            .ToListAsync(ct);
        return closed.Select(a => new WorkLogEntry(
            $"activity:{a.Id:N}", scope.OrgId, a.PropertyId, WorkKind.Other, WorkActor.Person, a.Action is null ? a.StaffUserId : a.ClosedBy, a.At)).ToList();
    }
}
