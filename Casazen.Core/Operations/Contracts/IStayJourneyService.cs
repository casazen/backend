using Casazen.Core.Authorization;
using Casazen.Core.Operations.Services;
using Casazen.Core.Users.Contracts;

namespace Casazen.Core.Operations.Contracts;

public sealed record StayBookingHeader(
    Guid BookingId,
    string BookingCode,
    string GuestName,
    Guid PropertyId,
    string PropertyName,
    string? PropertyShortCode,
    string Timezone,
    DateOnly Arrival,
    DateOnly Departure,
    DateTime ArrivalAtUtc,
    int GuestsExpected,
    int GuestsCompleted,
    bool Cancelled,
    DateTime? LastReminderAt,
    DateTime? NextReminderAt,
    string? ExpectedArrivalTime);

public sealed record StayJourneyEntry(StayBookingHeader Booking, StayJourney Journey);

public sealed record StayJourneyGuestReminders(bool SevenDaysBefore, bool TwoDaysBefore, bool ArrivalDayAt10);

public sealed record StayJourneyStepSetting(string Key, bool Enabled, bool Optional, string? Module, bool Available);

public sealed record StayJourneySettingsView(
    int BlockedThresholdHours, IReadOnlyList<int> AllowedThresholds, IReadOnlyList<StayJourneyStepSetting> Steps, StayJourneyGuestReminders GuestReminders, DateTime? UpdatedAt,
    UserReference? UpdatedBy = null);

public sealed record StayJourneySettingsCommand(int BlockedThresholdHours, IReadOnlyCollection<string> DisabledSteps, StayJourneyGuestReminders GuestReminders);

public sealed record CheckInReminderResult(DateTime SentAt, DateTime? NextAutomaticReminderAt);

public static class CheckInReminderErrors
{
    public const int MinimumHoursBetween = 12;
    public const string TooSoon = "checkin_reminder_too_soon";
    public const string TooSoonMessageKey = "CheckInReminderTooSoon";
}

public interface IStayJourneyService
{
    Task<StayJourneyEntry?> GetAsync(Guid orgId, Guid bookingId, CancellationToken ct = default);

    Task<IReadOnlyList<StayJourneyEntry>> ListAsync(
        Guid orgId, HostScope scope, DateOnly from, DateOnly to, Guid? propertyId, bool includeClosed, CancellationToken ct = default);

    /// <summary>The stays that arrived before <paramref name="day"/> and have not left yet.</summary>
    Task<IReadOnlyList<StayJourneyEntry>> InHouseAsync(Guid orgId, HostScope scope, DateOnly day, Guid? propertyId, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, StayJourney>> ForBookingsAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct = default);

    Task<StayJourneySettingsView> GetSettingsAsync(Guid orgId, CancellationToken ct = default);

    Task<StayJourneySettingsView> SaveSettingsAsync(Guid orgId, StayJourneySettingsCommand command, string userId, CancellationToken ct = default);

    Task RecordReminderAsync(Guid orgId, Guid bookingId, DateTime sentAt, CancellationToken ct = default);
}
