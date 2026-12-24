using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Utilities;

namespace Casazen.Core.Routines.Services;

public static class HostAutomationRules
{
    public const int OwnerDocumentReturnsDaysBefore = 5;
    public const int MaxChosen = 500;

    private static readonly TimeOnly FirstWritingHour = new(9, 0);
    private static readonly TimeOnly LastWritingHour = new(20, 0);

    public static IReadOnlyList<int> DaysOf(HostAutomationKind kind) => kind switch
    {
        HostAutomationKind.Balances => [3, 7],
        HostAutomationKind.GuestDocuments => [3, 1],
        HostAutomationKind.OwnerDocuments => [30, 14],
        _ => [0],
    };

    public static IReadOnlyList<HostAutomationMode> ModesOf(HostAutomationKind kind) => kind == HostAutomationKind.GuestDocuments
        ? [HostAutomationMode.Automatic, HostAutomationMode.Trial]
        : [HostAutomationMode.Automatic, HostAutomationMode.Prepare, HostAutomationMode.Trial];

    public static HostAutomation Default(Guid orgId, HostAutomationKind kind) => new()
    {
        OrgId = orgId,
        Kind = kind,
        Enabled = false,
        Mode = kind == HostAutomationKind.BookingRequests ? HostAutomationMode.Prepare : HostAutomationMode.Automatic,
        DaysBefore = DaysOf(kind)[0],
    };

    public static bool IsValid(HostAutomation settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Enum.IsDefined(settings.Kind)
               && Enum.IsDefined(settings.Condition)
               && DaysOf(settings.Kind).Contains(settings.DaysBefore)
               && ModesOf(settings.Kind).Contains(settings.Mode)
               && settings.PropertyIds.Length <= MaxChosen
               && settings.OwnerIds.Length <= MaxChosen
               && (settings.Kind != HostAutomationKind.BookingRequests
                   || settings.Mode != HostAutomationMode.Automatic
                   || settings.Condition == BookingRequestCondition.AllChecks);
    }

    public static DateOnly LocalDay(DateTime nowUtc, string? timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, RomeCalendar.ZoneOf(timeZone)));

    // Guests and owners are written to by day, where the home is.
    public static bool IsWritingHour(DateTime nowUtc, string? timeZone)
    {
        var time = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, RomeCalendar.ZoneOf(timeZone)));
        return time >= FirstWritingHour && time < LastWritingHour;
    }

    public static bool IsDue(DateOnly target, int daysBefore, DateOnly today) => today >= target.AddDays(-daysBefore) && today <= target;

    public static DateTime StartOfDayUtc(DateOnly day, string? timeZone) => RomeCalendar.ToUtc(day, TimeOnly.MinValue, RomeCalendar.ZoneOf(timeZone));
}
