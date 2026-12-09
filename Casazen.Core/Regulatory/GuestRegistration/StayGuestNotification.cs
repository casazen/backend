using Casazen.Core.Services;

namespace Casazen.Core.Regulatory.GuestRegistration;

public enum GuestNotificationKind
{
    Alloggiati = 0,

    Ticino = 1,

    SwissCanton = 2,
}

public enum SwissStayNotificationState
{
    Unknown = 0,

    ToNotify = 1,

    Notified = 2,

    NotRequired = 3,

    NotOwed = 4,
}

public static class StayGuestNotification
{
    private const string AnyStructureId = "-";

    public static GuestNotificationKind KindOf(string? country, SwissPlace? place)
    {
        if (!SwissPlace.IsSwissCountry(country))
            return GuestNotificationKind.Alloggiati;

        return place?.IsInTicino == true ? GuestNotificationKind.Ticino : GuestNotificationKind.SwissCanton;
    }

    // Alloggiati Web is an Italian duty: a Swiss stay is complete when its own notification can be made, the file of the Ticino police or the data the
    // other cantons ask, never when the Italian record is. The structure number is a fact of the property, not of the guests, so it is not asked here.
    public static bool IsSwissDataComplete(GuestNotificationKind kind, TicinoStayFacts stay, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(stay);
        return kind switch
        {
            GuestNotificationKind.Ticino => TicinoPoliceFile.Plan(AnyStructureId, [stay], today).Issues.Count == 0,
            GuestNotificationKind.SwissCanton => SwissAssistedNotification.Plan([stay], today).Issues.Count == 0,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only a Swiss notification is judged here."),
        };
    }

    public static bool IsDone(SwissStayNotificationState state) =>
        state is SwissStayNotificationState.Notified or SwissStayNotificationState.NotRequired or SwissStayNotificationState.NotOwed;
}
