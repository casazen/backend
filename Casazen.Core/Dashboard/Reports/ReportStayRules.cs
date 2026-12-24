using System.Linq.Expressions;
using System.Text.Json.Serialization;
using Casazen.Core.Entities;

namespace Casazen.Core.Dashboard.Reports;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportChannel
{
    Airbnb,
    BookingCom,
    Direct,
    Other,
}

public static class ReportStayRules
{
    /// <summary>A booking the host takes by phone is direct as one from the site: no channel brought it and none is paid for it.</summary>
    public static ReportChannel ChannelOf(BookingSource source) => source switch
    {
        BookingSource.Airbnb => ReportChannel.Airbnb,
        BookingSource.BookingCom => ReportChannel.BookingCom,
        BookingSource.Direct or BookingSource.Manual or BookingSource.Local => ReportChannel.Direct,
        _ => ReportChannel.Other,
    };

    /// <summary>
    /// A stay that was sold and then lost. A checkout nobody finished or a request the host declined was never a stay, so it is not a cancellation;
    /// a channel does not say why, so a missing reason counts.
    /// </summary>
    public static Expression<Func<Booking, bool>> IsLostStay() =>
        b => b.Status == BookingStatus.Cancelled
            && (b.CancellationReason == null || b.CancellationReason == BookingCancellationReason.GuestRequested);

    /// <summary>A stay sold at some moment, whether it is still there or was lost.</summary>
    public static Expression<Func<Booking, bool>> WasSold() =>
        b => b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn || b.Status == BookingStatus.CheckedOut
            || (b.Status == BookingStatus.Cancelled
                && (b.CancellationReason == null || b.CancellationReason == BookingCancellationReason.GuestRequested));

    /// <summary>Whether the host had the stay at that moment: already made and not yet cancelled.</summary>
    public static bool OnBooksAt(ReportStay stay, DateTime instantUtc)
    {
        ArgumentNullException.ThrowIfNull(stay);
        return stay.CreatedAt < instantUtc && (stay.CancelledAt is not { } cancelledAt || cancelledAt >= instantUtc);
    }

    /// <summary>
    /// The free nights between two taken ones that are too few for the minimum stay, so nobody can book them. A gap that reaches the end of the days read
    /// may be longer than it looks and is never one of these.
    /// </summary>
    /// <param name="readFrom">First night of <paramref name="nights"/>.</param>
    /// <param name="readTo">The day after the last night of <paramref name="nights"/>.</param>
    public static IReadOnlySet<DateTime> IsolatedNights(
        ReportPropertyNights nights, DateTime readFrom, DateTime readTo, Func<DateTime, int> minNightsOf)
    {
        ArgumentNullException.ThrowIfNull(nights);
        ArgumentNullException.ThrowIfNull(minNightsOf);

        var isolated = new HashSet<DateTime>();
        var gap = new List<DateTime>();
        for (var night = readFrom; night < readTo; night = night.AddDays(1))
        {
            if (nights.IsFree(night))
            {
                gap.Add(night);
                continue;
            }

            if (gap.Count > 0 && gap[0] > readFrom && gap.Count < minNightsOf(gap[0]))
                isolated.UnionWith(gap);
            gap.Clear();
        }

        return isolated;
    }
}
