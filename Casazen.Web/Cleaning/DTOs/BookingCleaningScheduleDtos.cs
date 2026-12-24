using System.ComponentModel.DataAnnotations;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;

namespace Casazen.Web.Cleaning.DTOs;

/// <summary>Times are on the clock of the property, without an offset (<c>2026-12-23T11:00</c>).</summary>
public sealed class MoveBookingCleaningRequest
{
    [Required]
    public DateTime? Start { get; set; }
}

public sealed class CancelBookingCleaningRequest
{
    [Required]
    [StringLength(500, MinimumLength = 1)]
    public string? Reason { get; set; }
}

public sealed class PlanOwnCleaningRequest
{
    public DateTime? Start { get; set; }

    [MaxLength(BookingCleaningScheduleRules.NotesMaxLength, ErrorMessage = "ServiceRequestNotesTooLong")]
    public string? Notes { get; set; }
}

public sealed record BookingCleaningScheduleDto(
    Guid BookingId,
    Guid PropertyId,
    BookingCleaningStateDto Cleaning,
    DateTime? CurrentStart,
    DateTime SuggestedStart,
    DateOnly CheckInDate,
    DateOnly CheckOutDate,
    int DurationMinutes,
    bool CanMove,
    bool SupplierFree)
{
    public static BookingCleaningScheduleDto From(BookingCleaningSchedule schedule) => new(
        schedule.BookingId,
        schedule.PropertyId,
        BookingCleaningStateDto.From(schedule.Cleaning),
        BookingCleaningTimes.Local(schedule.CurrentStart),
        BookingCleaningTimes.Local(schedule.SuggestedStart)!.Value,
        DateOnly.FromDateTime(schedule.CheckInDate),
        DateOnly.FromDateTime(schedule.CheckOutDate),
        schedule.DurationMinutes,
        schedule.CanMove,
        schedule.SupplierFree);
}

public sealed record BookingCleaningMoveDto(string Outcome, BookingCleaningStateDto Cleaning, DateTime Start)
{
    public static BookingCleaningMoveDto From(BookingCleaningMove move) => new(
        move.Outcome == BookingCleaningMoveOutcome.Moved ? "moved" : "unchanged",
        BookingCleaningStateDto.From(move.Cleaning),
        BookingCleaningTimes.Local(move.Start)!.Value);
}

public sealed record BookingCleaningCancelDto(string Outcome)
{
    public static BookingCleaningCancelDto From(BookingCleaningCancelOutcome outcome) =>
        new(outcome == BookingCleaningCancelOutcome.Cancelled ? "cancelled" : "alreadyCancelled");
}

public sealed record BookingCleaningSelfPlanDto(Guid ActivityId, DateTime Start)
{
    public static BookingCleaningSelfPlanDto From(BookingCleaningSelfPlan plan) =>
        new(plan.ActivityId, BookingCleaningTimes.Local(plan.Start)!.Value);
}
