using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.CheckIn.Services;

// A link issued after a completed check-in asks the identity again and nothing else. It stops asking once the verification is decided after it was issued
// (approved by anyone, rejected by a person) or the guest's part is over (the step closed, or the automatic check handed it to a person): the guest is then
// shown the check-in already done, not a verification that is no longer needed.
internal static class IdentityRedoSessions
{
    public static IQueryable<GuestCheckInSession> StillAsking(this IQueryable<GuestCheckInSession> sessions, AppDbContext db)
    {
        var redo = Redo(db);
        var answered = Answered(db, redo);
        return sessions.Where(s => redo.Any(r => r.Id == s.Id) && !answered.Any(a => a.Id == s.Id));
    }

    public static IQueryable<GuestCheckInSession> WithoutAnswered(this IQueryable<GuestCheckInSession> sessions, AppDbContext db)
    {
        var answered = Answered(db, Redo(db));
        return sessions.Where(s => !answered.Any(a => a.Id == s.Id));
    }

    private static IQueryable<GuestCheckInSession> Redo(AppDbContext db)
    {
        var all = db.GuestCheckInSessions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        return all.Where(s => s.Status != GuestCheckInSessionStatus.Completo && s.Status != GuestCheckInSessionStatus.AlloggiatiInviato
            && all.Any(c => c.OrgId == s.OrgId && c.BookingId == s.BookingId && c.CreatedAt < s.CreatedAt
                && (c.Status == GuestCheckInSessionStatus.Completo || c.Status == GuestCheckInSessionStatus.AlloggiatiInviato)));
    }

    private static IQueryable<GuestCheckInSession> Answered(AppDbContext db, IQueryable<GuestCheckInSession> redo)
    {
        var logs = db.BiometricVerificationLogs.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        return redo.Where(s => s.IdentityClosedAt != null
            || logs.Any(l => l.OrgId == s.OrgId && l.BookingId == s.BookingId && l.CreatedAt >= s.CreatedAt
                && (l.Outcome == BiometricOutcome.Accept
                    || (l.Method == VerificationMethod.Operator && l.Outcome == BiometricOutcome.Reject)
                    || (l.Method == VerificationMethod.Biometric && l.Outcome == BiometricOutcome.Escalate))));
    }
}
