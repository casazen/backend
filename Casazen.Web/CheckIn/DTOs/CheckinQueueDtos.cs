using Casazen.Core.CheckIn.Services;
using Casazen.Web.Operations.DTOs;
using Casazen.Web.Operations.Mapping;

namespace Casazen.Web.CheckIn.DTOs;

public sealed record CheckinCaseReasonDto(string Code, string Text);

public sealed record CheckinQueueItemDto(
    Guid BookingId,
    string BookingCode,
    string GuestName,
    int GuestsExpected,
    int GuestsCompleted,
    Guid PropertyId,
    string PropertyName,
    string? PropertyShortCode,
    string Timezone,
    DateOnly Arrival,
    DateOnly Departure,
    DateTime ArrivalAt,
    DateTime? DecideBy,
    bool ArrivalBlocked,
    IReadOnlyList<StayStepDto> Steps,
    DateTime? NextReminderAt,
    DateTime? LastReminderAt,
    CheckinCaseKind? CaseKind,
    CheckinCaseReasonDto? CaseReason)
{
    public static CheckinQueueItemDto From(CheckinQueueItem item, StayJourneyTexts texts, Func<string, string> reasonText)
    {
        var b = item.Booking;
        return new(
            b.BookingId, b.BookingCode, b.GuestName, b.GuestsExpected, b.GuestsCompleted, b.PropertyId, b.PropertyName, b.PropertyShortCode, b.Timezone,
            b.Arrival, b.Departure, b.ArrivalAtUtc, item.DecideBy, item.Journey.ArrivalBlocked,
            [.. CheckinQueueRules.StepsOf(item.Journey).Select(s => StayStepDto.From(s, item.Journey.InSwitzerland, texts))],
            b.NextReminderAt, b.LastReminderAt, item.Case?.Kind,
            item.Case?.ReasonCode is { } code ? new CheckinCaseReasonDto(code, reasonText(code)) : null);
    }
}

public sealed record CheckinQueuePageDto(CheckinQueueCounts Counts, IReadOnlyList<CheckinQueueItemDto> Items, int Page, int PageSize, int TotalCount);
