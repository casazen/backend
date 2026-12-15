using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Web.DTOs;

/// <summary>
/// Body of "Le mie prenotazioni" (BK-11, A3-10): the booking site, the booking code of the confirmation email and the
/// email the booking was made with. In the body, never in the URL, so neither code nor email end up in request logs.
/// A code in a wrong format is answered like a code that does not exist. The guest session has a body of its own
/// (<see cref="GuestSessionRequest"/>, which also takes the last four digits of the phone); this one stays the body of the lookups.
/// </summary>
public class GuestBookingLookupRequest : IPerEmailRateLimitedRequest, IGuestBookingCodeRequest
{
    [Required(ErrorMessage = "GuestBookingOrgRequired")]
    [MaxLength(100, ErrorMessage = "GuestBookingOrgRequired")]
    public string OrgSlug { get; set; } = string.Empty;

    [Required(ErrorMessage = "GuestBookingCodeRequired")]
    [MaxLength(64, ErrorMessage = "GuestBookingCodeInvalid")]
    public string BookingCode { get; set; } = string.Empty;

    [Required(ErrorMessage = "GuestBookingEmailRequired")]
    [EmailAddress(ErrorMessage = "GuestBookingEmailInvalid")]
    [MaxLength(255, ErrorMessage = "GuestBookingEmailInvalid")]
    public string Email { get; set; } = string.Empty;

    string? IPerEmailRateLimitedRequest.RateLimitScope => null;
}

public record GuestBookingLookupResponse(
    string BookingCode,
    GuestBookingStatus Status,
    PaymentOption PaymentOption,
    Guid PropertyId,
    string? PropertySlug,
    string PropertyName,
    string? PropertyCity,
    DateOnly CheckInDate,
    DateOnly CheckOutDate,
    int NumberOfAdults,
    int NumberOfChildren,
    decimal Lodging,
    decimal CleaningFee,
    decimal TouristTax,
    decimal TotalPrice,
    decimal PaidAmount,
    decimal RefundedAmount,
    string Currency,
    DateTime? ExpiresAt,
    DateOnly? DeferredChargeDate,
    GuestBookingHostContactResponse Host,
    GuestCheckInAccessResponse CheckIn)
{
    public static GuestBookingLookupResponse From(GuestBookingView view) => new(
        view.BookingCode,
        view.Status,
        view.PaymentOption,
        view.PropertyId,
        view.PropertySlug,
        view.PropertyName,
        view.PropertyCity,
        view.CheckInDate,
        view.CheckOutDate,
        view.NumberOfAdults,
        view.NumberOfChildren,
        view.Lodging,
        view.CleaningFee,
        view.TouristTax,
        view.TotalPrice,
        view.PaidAmount,
        view.RefundedAmount,
        view.Currency,
        view.ExpiresAt,
        view.DeferredChargeDate,
        new GuestBookingHostContactResponse(view.Host.Name, view.Host.Email),
        new GuestCheckInAccessResponse(view.CheckIn.Status, view.CheckIn.OpensOn, view.CheckIn.LinkSentAt));
}

public sealed record GuestBookingHostContactResponse(string? Name, string? Email);

public sealed record GuestCheckInAccessResponse(GuestCheckInAccessStatus Status, DateOnly? OpensOn, DateTime? LinkSentAt);

/// <summary>
/// The body of an anonymous call that names a booking by its booking code: "Le mie prenotazioni" (<see cref="GuestBookingLookupRequest"/>, BK-11)
/// and the guest session (<see cref="GuestSessionRequest"/>, DB-06a). The limits that count a code (<c>GuestSessionCodeRateLimiter</c>) read it
/// through this interface, whichever of the two bodies the action takes. The code is in the body, never in a URL.
/// </summary>
public interface IGuestBookingCodeRequest
{
    string BookingCode { get; }
}
