using System.ComponentModel.DataAnnotations;
using Casazen.Core.Guests.Contracts;
using Casazen.Web.Controllers;

namespace Casazen.Web.DTOs;

public class CreateGuestRequest
{
    [Required(ErrorMessage = "FirstNameRequired")]
    [MaxLength(100, ErrorMessage = "FirstNameTooLong")]
    public string FirstName { get; set; } = string.Empty;

    [Required(ErrorMessage = "LastNameRequired")]
    [MaxLength(100, ErrorMessage = "LastNameTooLong")]
    public string LastName { get; set; } = string.Empty;

    [Required(ErrorMessage = "EmailRequired")]
    [EmailAddress(ErrorMessage = "InvalidEmail")]
    [MaxLength(255, ErrorMessage = "EmailTooLong")]
    public string Email { get; set; } = string.Empty;

    [Phone(ErrorMessage = "InvalidPhone")]
    [MaxLength(20, ErrorMessage = "PhoneTooLong")]
    public string? PhoneNumber { get; set; }

    [MaxLength(500, ErrorMessage = "AddressTooLong")]
    public string? Address { get; set; }

    [MaxLength(50, ErrorMessage = "CityTooLong")]
    public string? City { get; set; }

    [MaxLength(10, ErrorMessage = "PostalCodeTooLong")]
    public string? PostalCode { get; set; }

    [MaxLength(100, ErrorMessage = "CountryTooLong")]
    public string? Country { get; set; }

    [MaxLength(1000, ErrorMessage = "NotesTooLong")]
    public string? Notes { get; set; }
}

/// <summary>
/// The search of the guest registry, in the body: the text is matched against the e-mail and the phone too, so it can be personal data that
/// must never be in a URL (proxy and access logs, browser history).
/// </summary>
public class GuestSearchRequest
{
    public string? Search { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = GuestsController.DefaultPageSize;

    public GuestListStatus? Status { get; set; }

    [MaxLength(100, ErrorMessage = "CountryTooLong")]
    public string? Country { get; set; }

    [MaxLength(10, ErrorMessage = "GuestListLanguageTooLong")]
    public string? Language { get; set; }

    public Guid? PropertyId { get; set; }

    public GuestListSort? Sort { get; set; }

    public Guid? SegmentId { get; set; }
}

public class UpdateGuestRequest
{
    [Required(ErrorMessage = "FirstNameRequired")]
    [MaxLength(100, ErrorMessage = "FirstNameTooLong")]
    public string FirstName { get; set; } = string.Empty;

    [Required(ErrorMessage = "LastNameRequired")]
    [MaxLength(100, ErrorMessage = "LastNameTooLong")]
    public string LastName { get; set; } = string.Empty;

    [Required(ErrorMessage = "EmailRequired")]
    [EmailAddress(ErrorMessage = "InvalidEmail")]
    [MaxLength(255, ErrorMessage = "EmailTooLong")]
    public string Email { get; set; } = string.Empty;

    [Phone(ErrorMessage = "InvalidPhone")]
    [MaxLength(20, ErrorMessage = "PhoneTooLong")]
    public string? PhoneNumber { get; set; }

    [MaxLength(500, ErrorMessage = "AddressTooLong")]
    public string? Address { get; set; }

    [MaxLength(50, ErrorMessage = "CityTooLong")]
    public string? City { get; set; }

    [MaxLength(10, ErrorMessage = "PostalCodeTooLong")]
    public string? PostalCode { get; set; }

    [MaxLength(100, ErrorMessage = "CountryTooLong")]
    public string? Country { get; set; }

    [MaxLength(1000, ErrorMessage = "NotesTooLong")]
    public string? Notes { get; set; }
}
