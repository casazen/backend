namespace Casazen.Core.Calendar.Contracts;

public enum CalendarChannelWay
{
    /// <summary>The site and the direct booking of CasaZen read the calendar where it is.</summary>
    Direct,

    ChannelManager,

    /// <summary>An iCal calendar carries the taken nights and nothing else.</summary>
    CalendarOnly,
}

/// <param name="Receives">A change of the price or of the rules of a night arrives there by itself: elsewhere a person repeats it by hand.</param>
public sealed record CalendarChannel(string Name, CalendarChannelWay Way, bool Receives);

/// <param name="RoomNotChosen">The house is on the channel manager but its room there was never chosen, so nothing is sent.</param>
public sealed record CalendarChannelReach(IReadOnlyList<CalendarChannel> Channels, bool RoomNotChosen)
{
    public static CalendarChannelReach None { get; } = new([], RoomNotChosen: false);
}
