using System.Text.Json.Serialization;

namespace Casazen.Core.Dashboard.Reports;

public sealed record ReportMeasures(
    decimal Revenue,
    int SoldNights,
    int AvailableNights,
    decimal? OccupancyRate,
    decimal? Adr,
    decimal? RevPar,
    int Stays,
    int UnpricedStays)
{
    public static ReportMeasures Of(ReportFigures figures)
    {
        ArgumentNullException.ThrowIfNull(figures);
        return new(
            figures.Revenue, figures.SoldNights, figures.AvailableNights, figures.OccupancyRate, figures.Adr, figures.RevPar, figures.StayCount,
            figures.UnpricedStays);
    }
}

/// <param name="DaysLeft">Days of the bucket still to pass: its numbers may grow.</param>
public sealed record ReportMoneyBucket(
    DateOnly From, DateOnly To, int DaysLeft, decimal Revenue, decimal? PreviousRevenue, decimal? Adr, decimal? PreviousAdr);

/// <summary>What is already booked for some days to come, beside what was booked for the same days a year earlier, on the same day of that year.</summary>
/// <param name="Previous">Null without a comparison, or when CasaZen had no booking for those days yet.</param>
/// <param name="Estimated">True when an imported booking is among those of a year ago: the day it reached CasaZen stands for the day it was made.</param>
public sealed record ReportBooked(DateOnly From, DateOnly To, decimal Revenue, decimal? Previous, bool Estimated);

public sealed record ReportPropertyRow(
    Guid Id,
    string Name,
    decimal Revenue,
    decimal? PreviousRevenue,
    decimal? OccupancyRate,
    decimal? Adr,
    decimal? RevPar,
    int Stays,
    decimal? Rating);

public sealed record ReportChannelShare(ReportChannel Channel, decimal Revenue, decimal Share, decimal? PreviousShare);

/// <param name="CommissionSaved">What the channels would have kept on the share that is now direct; an estimate, null when no commission is known.</param>
public sealed record ReportDirectGrowth(decimal Points, decimal? CommissionSaved);

/// <summary>The property whose revenue fell the most in the days already passed.</summary>
public sealed record ReportPropertyBelow(Guid Id, string Name, decimal ChangePercent, decimal? OccupancyRate, int PropertiesBelow);

public sealed record ReportIsolatedNights(DateOnly Month, int Nights, int LongestGap);

public sealed record ReportOverdue(decimal Amount, int Bookings, int Days);

public sealed record ReportWatch(ReportPropertyBelow? Below, ReportIsolatedNights? Isolated, ReportOverdue? Overdue);

public sealed record ReportOverview(
    ReportMeasures Current,
    ReportMeasures? Previous,
    ReportAgencyAmount? AgencyShare,
    decimal? PreviousAgencyShare,
    ReportBooked Booked,
    bool ByMonth,
    IReadOnlyList<ReportMoneyBucket> Buckets,
    IReadOnlyList<ReportChannelShare> Channels,
    ReportDirectGrowth? DirectGrowth,
    IReadOnlyList<ReportPropertyRow> Properties,
    ReportWatch Watch);

public sealed record ReportAgencyAmount(decimal? Amount, bool Estimated);

public sealed record ReportStayAverages(decimal? StayValue, decimal? StayNights, decimal? LeadDays, int LeadStays);

public sealed record ReportLostStays(decimal Revenue, int Stays);

public sealed record ReportWeekPart(int SoldNights, int AvailableNights, decimal? OccupancyRate, decimal? Adr, decimal? PointValue);

public sealed record ReportPickupRow(Guid Id, string Name, int NewNights, decimal NewRevenue, int LostNights, decimal LostRevenue)
{
    public decimal Balance => NewRevenue - LostRevenue;
}

public sealed record ReportPickup(DateOnly From, DateOnly To, bool Estimated, IReadOnlyList<ReportPickupRow> Rows);

public sealed record ReportRevenue(
    ReportMeasures Current,
    ReportMeasures? Previous,
    ReportStayAverages Averages,
    ReportStayAverages? PreviousAverages,
    ReportLostStays Lost,
    ReportLostStays? PreviousLost,
    bool ByMonth,
    IReadOnlyList<ReportMoneyBucket> Buckets,
    IReadOnlyList<ReportPropertyRow> Properties,
    IReadOnlyList<ReportBooked> Booked,
    ReportWeekPart Weekend,
    ReportWeekPart Weekdays,
    ReportPickup Pickup);

public sealed record ReportOccupancyMeasures(int SoldNights, int AvailableNights, decimal? OccupancyRate);

public sealed record ReportOccupancyBucket(DateOnly From, DateOnly To, int DaysLeft, decimal? OccupancyRate, decimal? PreviousOccupancyRate);

public sealed record ReportOccupancyProperty(Guid Id, string Name, decimal OccupancyRate);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportNight
{
    Sold,
    Held,
    Free,
    Isolated,
    Closed,
    NotYet,
}

public sealed record ReportNightsRow(Guid Id, string Name, IReadOnlyList<ReportNight> Nights);

public sealed record ReportNightsMonth(DateOnly Month, int Nights, int Free, int Isolated, int Closed, int LongestGap, IReadOnlyList<ReportNightsRow> Rows);

public sealed record ReportStayLength(int From, int? To, int Stays);

public sealed record ReportOccupancy(
    ReportOccupancyMeasures Current,
    ReportOccupancyMeasures? Previous,
    ReportNightsMonth NextMonth,
    ReportOccupancyProperty? Fullest,
    ReportOccupancyProperty? Emptiest,
    bool ByMonth,
    IReadOnlyList<ReportOccupancyBucket> Buckets,
    IReadOnlyList<ReportStayLength> Lengths);

/// <param name="UnknownStays">Stays of the channel whose commission neither the channel nor the settings say: their price is all in <paramref name="Net"/>.</param>
public sealed record ReportChannelRow(
    ReportChannel Channel,
    decimal Revenue,
    decimal Share,
    decimal Commission,
    decimal Net,
    decimal? NetPerNight,
    decimal? CancellationRate,
    int Stays,
    int EstimatedStays,
    int UnknownStays);

public sealed record ReportChannelTotals(
    decimal Revenue, decimal Commission, decimal Net, decimal? DirectShare, decimal? CancellationRate, int EstimatedStays, int UnknownStays);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportChannelStatus
{
    Active,
    Late,
    Failed,
    Waiting,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportChannelLink
{
    Calendar,
    Manager,
    Site,
}

/// <summary>A channel as the calendars, the channel manager or the site see it, the worst of its properties deciding the status.</summary>
public sealed record ReportChannelState(string Name, ReportChannelLink Link, ReportChannelStatus Status, DateTime? UpdatedAt, int Properties, int ToCheck);

public sealed record ReportChannels(
    ReportChannelTotals Current,
    ReportChannelTotals? Previous,
    IReadOnlyList<ReportChannelRow> Rows,
    IReadOnlyList<ReportChannelShare> Shares,
    IReadOnlyList<ReportChannelState> States);
