using Casazen.Core.Authorization;
using Casazen.Core.CheckIn.Contracts;
using Casazen.Core.CheckIn.Services;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.CheckIn.Services;

public sealed class CheckinQueueService(AppDbContext db, IStayJourneyService journeys, TimeProvider clock) : ICheckinQueueService
{
    public async Task<CheckinQueuePage> ListAsync(Guid orgId, HostScope scope, CheckinQueueQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = clock.GetUtcNow().UtcDateTime;
        var entries = await journeys.ListAsync(orgId, scope, query.From, query.To, query.PropertyId, includeClosed: true, ct);
        var items = entries.Select(e =>
        {
            var today = DateOnly.FromDateTime(TimezoneHelper.ConvertUtcToLocal(now, e.Booking.Timezone));
            var filter = CheckinQueueRules.FilterOf(e, today);
            return new CheckinQueueItem(e.Booking, e.Journey, filter, CheckinQueueRules.DecideByOf(e.Journey, filter), null);
        }).ToList();

        var page = CheckinQueueRules.Page(items, query.Filter, query.Page, query.PageSize);
        var cases = await CasesAsync(orgId, [.. page.Items.Select(i => i.Booking.BookingId)], ct);
        return page with { Items = [.. page.Items.Select(i => i with { Case = cases.GetValueOrDefault(i.Booking.BookingId) })] };
    }

    private async Task<Dictionary<Guid, CheckinCase>> CasesAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, CheckinCase>();
        if (bookingIds.Count == 0)
            return result;
        var ids = bookingIds.ToList();

        var open = await db.GuestCheckInSessions.AsNoTracking()
            .Where(s => s.OrgId == orgId && ids.Contains(s.BookingId)).Unanswered(db)
            .Select(s => new { s.BookingId, s.CreatedAt, Manual = s.OperatorRequestedAt != null || s.BiometricConsentRefusedAt != null })
            .ToListAsync(ct);
        var photo = (await VerificationHandOff.AwaitingReplacementPhoto(db, orgId).Where(id => ids.Contains(id)).ToListAsync(ct)).ToHashSet();
        var automatic = (await db.BiometricVerificationLogs.AsNoTracking()
                .Where(l => l.OrgId == orgId && ids.Contains(l.BookingId) && l.Method != VerificationMethod.Operator)
                .Select(l => new { l.BookingId, l.ReasonsJson, l.CreatedAt })
                .ToListAsync(ct))
            .GroupBy(l => l.BookingId)
            .ToDictionary(g => g.Key, g => CheckinCaseReasons.Of(VerificationReasons.Parse(g.OrderByDescending(l => l.CreatedAt).First().ReasonsJson)));

        foreach (var session in open.GroupBy(s => s.BookingId).Select(g => g.OrderByDescending(s => s.CreatedAt).First()))
        {
            var kind = session.Manual ? CheckinCaseKind.ManualApproval : CheckinCaseKind.Verification;
            var reason = automatic.GetValueOrDefault(session.BookingId);
            result[session.BookingId] = new CheckinCase(kind, kind == CheckinCaseKind.Verification ? reason ?? CheckinCaseReasons.Other : reason);
        }

        foreach (var bookingId in photo.Where(id => !result.ContainsKey(id)))
            result[bookingId] = new CheckinCase(CheckinCaseKind.PhotoRequested, automatic.GetValueOrDefault(bookingId));
        return result;
    }
}
