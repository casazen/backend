namespace Casazen.Core.Regulatory;

/// <summary>
/// The days whose receipt may hold the communication of a stay: the portal dates a receipt with the day of the send, which is the arrival day or, within the
/// 24 hours of the law, the day after.
/// </summary>
public static class AlloggiatiReceiptDays
{
    public static IReadOnlyList<DateOnly> Of(DateTime checkInDate)
    {
        var arrival = DateOnly.FromDateTime(checkInDate);
        return [arrival, arrival.AddDays(1)];
    }
}
