using Casazen.Core.Exceptions;
using Casazen.Core.Models;
using Casazen.Core.Multitenancy;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Routines.Services;

/// <summary>
/// Applies the change of a stay a guest asked for and accepted at its price in the portal. What it does not apply stays waiting for the host, as without a routine.
/// </summary>
public sealed class RoutineStayChangeAction(IServiceScopeFactory scopes)
{
    public async Task<RoutineActionResult> ExecuteAsync(
        Guid orgId, int index, RoutineAction action, IReadOnlyDictionary<string, object?> payload, CancellationToken ct)
    {
        if (StayChangeRules.Read(action) is not { } limits)
            return RoutineActionResult.Failed(index, action.Type, RoutineCodes.ActionConfigInvalid);
        if (!RoutinePayload.TryGetId(payload, "bookingId", out var bookingId) || !RoutinePayload.TryGetId(payload, "stayChangeId", out var changeId))
            return RoutineActionResult.Blocked(index, action.Type, RoutineCodes.StayChangeMissing);

        // A scope of its own: an edit that is refused half way leaves its changes in the context, and the engine saves its log with the one it has.
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var change = await db.GuestStayChanges.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == changeId && c.BookingId == bookingId && c.OrgId == orgId, ct);
        if (change is null || change.RejectedAt is not null)
            return RoutineActionResult.Blocked(index, action.Type, RoutineCodes.StayChangeMissing);
        if (change.ApprovedAt is not null)
            return RoutineActionResult.Done(index, action.Type);
        if (!StayChangeRules.Allows(limits, change))
            return RoutineActionResult.Blocked(index, action.Type, RoutineCodes.StayChangeOutsideLimits);

        try
        {
            // Whoever switched the routine on may handle payments: the API asks for it. Not cancellable: money may already have moved.
            await scope.ServiceProvider.GetRequiredService<IHostBookingService>().UpdateAsync(
                HostBookingUpdate.ForGuestChange(change, requestedByUserId: null, canMoveMoney: true), CancellationToken.None);
            return RoutineActionResult.Done(index, action.Type);
        }
        catch (DomainException ex)
        {
            return RoutineActionResult.Blocked(index, action.Type, ex.Code ?? RoutineCodes.ActionError);
        }
    }
}
