using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Checks;

/// <summary>Where the stay of the case is, read from the booking.</summary>
public abstract class BookingStatusCheck(AppDbContext db) : IAgentGoalCheck
{
    public abstract string Code { get; }

    protected abstract bool Passes(BookingStatus status);

    // False only when it can never become true: a stay that has not started yet is not a refusal.
    protected virtual bool MayStillPass(BookingStatus status) => status != BookingStatus.Cancelled;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var status = await db.Bookings.AsNoTracking()
            .Where(booking => booking.Id == context.Subject.BookingId && booking.OrgId == context.OrgId)
            .Select(booking => (BookingStatus?)booking.Status)
            .FirstOrDefaultAsync(ct);
        if (status is not { } known)
            return AgentCheckResult.No("booking.missing");
        if (Passes(known))
            return AgentCheckResult.Yes();
        return MayStillPass(known) ? AgentCheckResult.NotYet(AgentReasons.CheckPending) : AgentCheckResult.No("booking.cancelled");
    }
}

public sealed class BookingConfirmedCheck(AppDbContext db) : BookingStatusCheck(db)
{
    public override string Code => "booking.confirmed";

    protected override bool Passes(BookingStatus status) => status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut;
}

public sealed class BookingCheckedInCheck(AppDbContext db) : BookingStatusCheck(db)
{
    public override string Code => "booking.checked_in";

    protected override bool Passes(BookingStatus status) => status is BookingStatus.CheckedIn or BookingStatus.CheckedOut;
}

public sealed class BookingCheckedOutCheck(AppDbContext db) : BookingStatusCheck(db)
{
    public override string Code => "booking.checked_out";

    protected override bool Passes(BookingStatus status) => status == BookingStatus.CheckedOut;
}
