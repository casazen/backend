namespace Casazen.Core.Options;

/// <summary>
/// The <c>Octorate:Calendar</c> section (E08/F05/US02/T01, NF-36, D7): how the calendar of a property is sent to the channel manager. Nothing here is
/// required and nothing fails the startup: a value out of range is brought into it by the accessors that the code reads
/// (<see cref="MaxDays"/>, <see cref="RoomDaysPerUnit"/>, <see cref="Reserve"/>, <see cref="Horizon"/>, <see cref="NoMaxStayNights"/>), never an error.
/// </summary>
public sealed class OctorateCalendarOptions
{
    public const string SectionName = "Octorate:Calendar";

    public const int DefaultMaxDaysPerCall = 62;

    public const int DefaultRoomDaysPerQuotaUnit = 15;

    public const int DefaultQuotaReserve = 20;

    public const int DefaultHorizonDays = 365;

    public const int MaxHorizonDays = 730;

    public int MaxDaysPerCall { get; set; } = DefaultMaxDaysPerCall;

    public int RoomDaysPerQuotaUnit { get; set; } = DefaultRoomDaysPerQuotaUnit;

    public int QuotaReserve { get; set; } = DefaultQuotaReserve;

    public OctorateCloseNightsWith CloseNightsWith { get; set; } = OctorateCloseNightsWith.StopSells;

    public int? NoMaxStay { get; set; }

    public int HorizonDays { get; set; } = DefaultHorizonDays;

    public int MaxDays => MaxDaysPerCall is >= 1 and <= 366 ? MaxDaysPerCall : DefaultMaxDaysPerCall;

    public int RoomDaysPerUnit => RoomDaysPerQuotaUnit >= 1 ? RoomDaysPerQuotaUnit : DefaultRoomDaysPerQuotaUnit;

    public int Reserve => QuotaReserve >= 0 ? QuotaReserve : DefaultQuotaReserve;

    public int Horizon => HorizonDays is >= 1 and <= MaxHorizonDays ? HorizonDays : DefaultHorizonDays;

    public int? NoMaxStayNights => NoMaxStay is >= 1 ? NoMaxStay : null;
}

public enum OctorateCloseNightsWith
{
    StopSells = 0,

    Availability = 1,
}
