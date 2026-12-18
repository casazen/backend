using Casazen.Core.Operations.Services;

namespace Casazen.Web.Operations.DTOs;

public sealed record StayTaskDto(
    string Id,
    string Type,
    Guid BookingId,
    string BookingCode,
    string GuestName,
    Guid PropertyId,
    string PropertyName,
    string? PropertyShortCode,
    DateOnly Arrival,
    DateTime? DueAt,
    StayActor Actor,
    bool ArrivalBlocked,
    string Text,
    Guid? RefId,
    bool CanDecide);

public sealed record StayTaskDayDto(DateOnly Day, IReadOnlyList<StayTaskDto> Tasks);

public sealed record StayTaskPageDto(DateOnly From, DateOnly To, StayTaskCounts Counts, IReadOnlyList<StayTaskDayDto> Days);
