using System.ComponentModel.DataAnnotations;
using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;

namespace Casazen.Web.Cleaning.DTOs;

public sealed class AssignBookingCleaningRequest
{
    [Required]
    public Guid? SupplierOrgId { get; set; }

    /// <summary>The start on the clock of the property (<c>2026-12-22T11:00</c>); omitted, the time the stay asks for.</summary>
    public DateTime? Start { get; set; }

    [MaxLength(BookingCleaningScheduleRules.NotesMaxLength, ErrorMessage = "ServiceRequestNotesTooLong")]
    public string? Notes { get; set; }
}

public sealed record BookingCleaningStateDto(Guid ServiceRequestId, string Status, Guid SupplierOrgId, string? SupplierName)
{
    public static BookingCleaningStateDto From(BookingCleaningState state) =>
        new(state.ServiceRequestId, state.Status.ToString(), state.SupplierOrgId, state.SupplierName);
}

public sealed record BookingCleaningCandidateDto(
    Guid SupplierOrgId,
    string Name,
    bool Own,
    bool IsDefault,
    int? AgreedPriceCents,
    bool? Free,
    DateTime? FreeFrom)
{
    public static BookingCleaningCandidateDto From(BookingCleaningCandidate candidate) =>
        new(
            candidate.SupplierOrgId,
            candidate.Name,
            candidate.Own,
            candidate.IsDefault,
            candidate.AgreedPriceCents,
            candidate.Free,
            BookingCleaningTimes.Local(candidate.FreeFrom));
}

public sealed record BookingCleaningOptionsDto(
    Guid BookingId,
    Guid PropertyId,
    DateOnly CheckOutDate,
    BookingCleaningStateDto? Cleaning,
    IReadOnlyList<BookingCleaningCandidateDto> Candidates,
    DateTime? SuggestedStart,
    int? DurationMinutes,
    string? Currency)
{
    public static BookingCleaningOptionsDto From(BookingCleaningOptions options) => new(
        options.BookingId,
        options.PropertyId,
        DateOnly.FromDateTime(options.CheckOutDate),
        options.Cleaning is null ? null : BookingCleaningStateDto.From(options.Cleaning),
        options.Candidates.Select(BookingCleaningCandidateDto.From).ToList(),
        BookingCleaningTimes.Local(options.SuggestedStart),
        options.DurationMinutes,
        options.Currency);
}

public sealed record BookingCleaningAssignmentDto(string Outcome, BookingCleaningStateDto Cleaning)
{
    public static BookingCleaningAssignmentDto From(BookingCleaningAssignment assignment) => new(
        assignment.Outcome switch
        {
            BookingCleaningAssignOutcome.Created => "created",
            BookingCleaningAssignOutcome.Reassigned => "reassigned",
            _ => "unchanged",
        },
        BookingCleaningStateDto.From(assignment.Cleaning));
}

internal static class BookingCleaningTimes
{
    // A time on the clock of the property: with no kind it is written without an offset, so no browser moves it to its own zone.
    public static DateTime? Local(DateTime? value) =>
        value is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Unspecified) : null;
}
