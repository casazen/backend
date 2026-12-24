using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Platform;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Messages.Services;

/// <summary>Which conversations of a channel wait for an answer.</summary>
internal static class OtaThreadReplies
{
    public static DateTime OpenFrom(DateTimeOffset now) => RomeCalendar.TodayAt(now).AddDays(-GuestMessageRules.ClosedAfterCheckOutDays);

    /// <summary>
    /// The guest had the last word, unless the stay and the message are both long over. Where nothing is really delivered, a reply the channel
    /// refused still counts: the guest of a trial never gets it and nobody can send it again. In production it does not: the guest is waiting.
    /// </summary>
    public static Expression<Func<OtaMessageThread, bool>> Waiting(AppDbContext db, DateTime openFrom, OutsideDelivery delivery)
    {
        var real = delivery.Real;
        return t => !t.IsArchived
            && t.LastMessageDirection == OtaMessageDirection.Inbound
            && !(t.Booking != null && t.Booking.CheckOutDate < openFrom && t.LastMessageAt < openFrom)
            && (real || !db.OtaMessages.Any(m => m.OrgId == t.OrgId && m.ThreadId == t.Id
                && m.Direction == OtaMessageDirection.Outbound && m.Origin != MessageOrigin.Automation && m.SentAt >= t.LastMessageAt));
    }
}
