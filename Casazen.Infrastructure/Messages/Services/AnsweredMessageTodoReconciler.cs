using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Platform;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Messages.Services;

/// <summary>Closes the «Reply» items whose conversation was answered, or can no longer be answered.</summary>
public sealed class AnsweredMessageTodoReconciler(
    AppDbContext db,
    IInternalActivityService activities,
    TimeProvider clock,
    OutsideDelivery? delivery = null)
{
    public async Task ReconcileAsync(HostScope scope, CancellationToken ct)
    {
        var closedFrom = OtaThreadReplies.OpenFrom(clock.GetUtcNow());
        var real = (delivery ?? OutsideDelivery.Default).Real;
        var open = db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.ActivityType == nameof(ActivityType.MessageToReply) && a.EntityId != null && a.CompletedAt == null)
            .InScope(scope);

        // A message the assistant left to a person is not answered by what the assistant wrote later about something else.
        var answered = await open
            .Where(a =>
                (a.EntityType == InternalActivity.BookingEntityType
                    && (db.GuestMessages.Any(m => m.OrgId == a.OrgId && m.Thread.BookingId == a.EntityId
                            && m.Sender == GuestMessageSender.Host && m.CreatedAt >= a.CreatedAt
                            && (m.Origin == MessageOrigin.Person
                                || (m.Origin == MessageOrigin.Assistant
                                    && !db.AssistantDecisionLogs.Any(l => l.ActivityId == a.Id && l.Decision == AssistantDecision.Escalated))))
                        || db.Bookings.Any(b => b.Id == a.EntityId && b.CheckOutDate < closedFrom)))
                || (a.EntityType == nameof(OtaMessageThread)
                    && (db.OtaMessages.Any(m => m.OrgId == a.OrgId && m.ThreadId == a.EntityId
                            && m.Direction == OtaMessageDirection.Outbound && m.SentAt >= a.CreatedAt
                            && (!real || (m.DeliveryState != OtaMessageDeliveryState.Error && m.DeliveryState != OtaMessageDeliveryState.ManualVerify))
                            && (m.Origin == MessageOrigin.Person
                                || (m.Origin == MessageOrigin.Assistant
                                    && !db.AssistantDecisionLogs.Any(l => l.ActivityId == a.Id && l.Decision == AssistantDecision.Escalated))))
                        || db.OtaMessageThreads.Any(t => t.Id == a.EntityId && t.Booking != null
                            && t.Booking.CheckOutDate < closedFrom && t.LastMessageAt < closedFrom))))
            .Select(a => a.Id)
            .ToListAsync(ct);

        foreach (var id in answered)
            await activities.CloseAsync(id, InternalActivity.ClosedBySystem, ct);
    }
}
