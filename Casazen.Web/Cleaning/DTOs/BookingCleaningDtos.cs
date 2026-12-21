using System.ComponentModel.DataAnnotations;
using Casazen.Core.Cleaning.Contracts;

namespace Casazen.Web.Cleaning.DTOs;

public sealed class AssignBookingCleaningRequest
{
    [Required]
    public Guid? SupplierOrgId { get; set; }
}

public sealed record BookingCleaningStateDto(Guid ServiceRequestId, string Status, Guid SupplierOrgId, string? SupplierName)
{
    public static BookingCleaningStateDto From(BookingCleaningState state) =>
        new(state.ServiceRequestId, state.Status.ToString(), state.SupplierOrgId, state.SupplierName);
}

public sealed record BookingCleaningCandidateDto(Guid SupplierOrgId, string Name, bool Own, bool IsDefault)
{
    public static BookingCleaningCandidateDto From(BookingCleaningCandidate candidate) =>
        new(candidate.SupplierOrgId, candidate.Name, candidate.Own, candidate.IsDefault);
}

public sealed record BookingCleaningOptionsDto(
    Guid BookingId,
    Guid PropertyId,
    DateOnly CheckOutDate,
    BookingCleaningStateDto? Cleaning,
    IReadOnlyList<BookingCleaningCandidateDto> Candidates)
{
    public static BookingCleaningOptionsDto From(BookingCleaningOptions options) => new(
        options.BookingId,
        options.PropertyId,
        DateOnly.FromDateTime(options.CheckOutDate),
        options.Cleaning is null ? null : BookingCleaningStateDto.From(options.Cleaning),
        options.Candidates.Select(BookingCleaningCandidateDto.From).ToList());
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
