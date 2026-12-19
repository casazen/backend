using Casazen.Core.Entities;
using Casazen.Core.Guests.Contracts;
using Casazen.Infrastructure.Services;

namespace Casazen.Web.DTOs;

// The fields after CreatedAt are filled only with GuestListInsights on. Email, PhoneNumber, MarketingConsent and MarketingConsentChannels
// are null for a caller without guest.read: it sees who stays and when, not how to reach them.
public sealed class GuestSummaryDto
{
    public Guid Id { get; init; }
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string? Email { get; init; } = string.Empty;
    public string? PhoneNumber { get; init; } = string.Empty;
    public string City { get; init; } = string.Empty;
    public string Country { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public string? Language { get; init; }
    public int? StaysCount { get; init; }
    public bool? IsInHouse { get; init; }
    public GuestStayReferenceDto? NextStay { get; init; }
    public GuestStayReferenceDto? LastStay { get; init; }
    public decimal? TotalSpent { get; init; }
    public string? TotalSpentCurrency { get; init; }
    public GuestMarketingConsentState? MarketingConsent { get; init; }
    public IReadOnlyList<string>? MarketingConsentChannels { get; init; }
}

public sealed record GuestStayReferenceDto(
    Guid BookingId, Guid PropertyId, string PropertyName, string? PropertyCode, DateTime CheckInDate, DateTime CheckOutDate);

public sealed record GuestListCountsDto(int All, int InHouse, int ArrivingSoon, int Returning, int? MarketingConsent);

public sealed class GuestListPageDto : PagedResultDto<GuestSummaryDto>
{
    public GuestListCountsDto? Counts { get; init; }

    public bool? PersonalDataHidden { get; init; }
}

/// <summary>
/// Guest detail of <c>/api/guests/{id}</c> (TN-1). Replaces the entity: no navigation properties
/// (bookings, Alloggiati reports), no tenant key, no storage path of the document scan and no consent IP.
/// The document number is masked like everywhere else in the app (CO-14): the full number only comes from the audited
/// <c>GET /api/guests/{id}/document-number</c>.
/// </summary>
public sealed class GuestDto
{
    public Guid Id { get; init; }
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string PhoneNumber { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public string City { get; init; } = string.Empty;
    public string PostalCode { get; init; } = string.Empty;
    public string Country { get; init; } = string.Empty;

    public DateTime? DateOfBirth { get; init; }
    public string PlaceOfBirth { get; init; } = string.Empty;
    public string Nationality { get; init; } = string.Empty;
    public Gender? Gender { get; init; }
    public GuestDocumentType? DocumentType { get; init; }
    public string? DocumentNumberMasked { get; init; }
    public DateTime? DocumentIssueDate { get; init; }
    public DateTime? DocumentExpiryDate { get; init; }
    public string DocumentIssuingCountry { get; init; } = string.Empty;
    public bool HasDocumentScan { get; init; }

    public string Notes { get; init; } = string.Empty;

    public DateTime? DataProcessingConsentDate { get; init; }
    public DateTime? ConsentDate { get; init; }
    public string ConsentVersion { get; init; } = string.Empty;
    public bool MarketingConsent { get; init; }
    public DateTime? MarketingConsentDate { get; init; }
    public DateTime? DataRetentionExpiryDate { get; init; }
    public string DataProcessingPurpose { get; init; } = string.Empty;
    public bool ErasureRequested { get; init; }
    public DateTime? ErasureRequestedDate { get; init; }
    public DateTime? DataAnonymizedDate { get; init; }
    public bool IsDeleted { get; init; }
    public DateTime? DeletedAt { get; init; }
    public string DeletionReason { get; init; } = string.Empty;

    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

public static class GuestDtoMapper
{
    public static GuestSummaryDto ToSummary(Guest guest) => new()
    {
        Id = guest.Id,
        FirstName = guest.FirstName,
        LastName = guest.LastName,
        Email = guest.Email,
        PhoneNumber = guest.PhoneNumber,
        City = guest.City,
        Country = guest.Country,
        CreatedAt = guest.CreatedAt,
    };

    public static GuestSummaryDto ToSummary(GuestListRow row, bool withPersonalData) => new()
    {
        Id = row.Guest.Id,
        FirstName = row.Guest.FirstName,
        LastName = row.Guest.LastName,
        Email = withPersonalData ? row.Guest.Email : null,
        PhoneNumber = withPersonalData ? row.Guest.PhoneNumber : null,
        City = row.Guest.City,
        Country = row.Guest.Country,
        CreatedAt = row.Guest.CreatedAt,
        Language = row.Language,
        StaysCount = row.StaysCount,
        IsInHouse = row.IsInHouse,
        NextStay = ToDto(row.NextStay),
        LastStay = ToDto(row.LastStay),
        TotalSpent = row.TotalSpent,
        TotalSpentCurrency = row.TotalSpentCurrency,
        MarketingConsent = withPersonalData ? row.MarketingConsent : null,
        MarketingConsentChannels = withPersonalData ? row.MarketingConsentChannels : null,
    };

    private static GuestStayReferenceDto? ToDto(GuestStayReference? stay) =>
        stay is null
            ? null
            : new GuestStayReferenceDto(stay.BookingId, stay.PropertyId, stay.PropertyName, stay.PropertyCode, stay.CheckInDate, stay.CheckOutDate);

    public static GuestDto ToDto(Guest guest) => new()
    {
        Id = guest.Id,
        FirstName = guest.FirstName,
        LastName = guest.LastName,
        Email = guest.Email,
        PhoneNumber = guest.PhoneNumber,
        Address = guest.Address,
        City = guest.City,
        PostalCode = guest.PostalCode,
        Country = guest.Country,
        DateOfBirth = guest.DateOfBirth,
        PlaceOfBirth = guest.PlaceOfBirth,
        Nationality = guest.Nationality,
        Gender = guest.Gender,
        DocumentType = guest.DocumentType,
        DocumentNumberMasked = GuestCheckInService.MaskDocumentNumber(guest.DocumentNumber),
        DocumentIssueDate = guest.DocumentIssueDate,
        DocumentExpiryDate = guest.DocumentExpiryDate,
        DocumentIssuingCountry = guest.DocumentIssuingCountry,
        HasDocumentScan = !string.IsNullOrWhiteSpace(guest.DocumentScanUrl),
        Notes = guest.Notes,
        DataProcessingConsentDate = guest.DataProcessingConsentDate,
        ConsentDate = guest.ConsentDate,
        ConsentVersion = guest.ConsentVersion,
        MarketingConsent = guest.MarketingConsent,
        MarketingConsentDate = guest.MarketingConsentDate,
        DataRetentionExpiryDate = guest.DataRetentionExpiryDate,
        DataProcessingPurpose = guest.DataProcessingPurpose,
        ErasureRequested = guest.ErasureRequested,
        ErasureRequestedDate = guest.ErasureRequestedDate,
        DataAnonymizedDate = guest.DataAnonymizedDate,
        IsDeleted = guest.IsDeleted,
        DeletedAt = guest.DeletedAt,
        DeletionReason = guest.DeletionReason,
        CreatedAt = guest.CreatedAt,
        UpdatedAt = guest.UpdatedAt,
    };
}

public sealed class GuestDocumentNumberDto
{
    public Guid GuestId { get; init; }
    public string DocumentNumber { get; init; } = string.Empty;
}
