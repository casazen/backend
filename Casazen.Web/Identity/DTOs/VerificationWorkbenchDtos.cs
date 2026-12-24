using System.ComponentModel.DataAnnotations;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Infrastructure.Identity;
using Casazen.Infrastructure.Identity.Services;

namespace Casazen.Web.DTOs.Verification;

public sealed class VerificationDocumentDto
{
    [MaxLength(100)]
    public string? FirstName { get; set; }

    [MaxLength(100)]
    public string? LastName { get; set; }

    public DateOnly? BirthDate { get; set; }

    [MaxLength(100)]
    public string? Nationality { get; set; }

    [MaxLength(60)]
    public string? DocumentType { get; set; }

    [MaxLength(60)]
    public string? DocumentNumber { get; set; }

    [MaxLength(100)]
    public string? IssuingCountry { get; set; }

    [MaxLength(100)]
    public string? IssuePlace { get; set; }

    public DateOnly? ExpiryDate { get; set; }

    public IdentityRegisterDocument ToDocument() => new(
        Clean(FirstName), Clean(LastName), BirthDate, Clean(Nationality), Clean(DocumentType),
        Clean(DocumentNumber), Clean(IssuingCountry), Clean(IssuePlace), ExpiryDate);

    public static VerificationDocumentDto? From(IdentityRegisterDocument? document) => document is null ? null : new()
    {
        FirstName = document.FirstName,
        LastName = document.LastName,
        BirthDate = document.BirthDate,
        Nationality = document.Nationality,
        DocumentType = document.DocumentType,
        DocumentNumber = document.DocumentNumber,
        IssuingCountry = document.IssuingCountry,
        IssuePlace = document.IssuePlace,
        ExpiryDate = document.ExpiryDate,
    };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record DocumentReadingDto(
    string? FirstName, string? LastName, DateOnly? BirthDate, string? DocumentNumber, string? Nationality, DateOnly? ExpiryDate);

public sealed record DocumentComparisonDto(bool Read, bool? Names, bool? BirthDate, bool? DocumentNumber, bool? Nationality, bool? Expired)
{
    /// <summary>The values read on the document, while the evidence of the review is kept; null after the decision or when they were not kept.</summary>
    public DocumentReadingDto? Values { get; init; }

    public static DocumentComparisonDto? From(DocumentCheck? check, DocumentReadingEvidence? reading) => check is null
        ? null
        : new(check.MrzRead, check.NamesConsistent, check.BirthDateConsistent, check.DocumentNumberConsistent, check.NationalityConsistent, check.Expired)
        {
            Values = reading is null
                ? null
                : new(reading.FirstName, reading.LastName, reading.BirthDate, reading.DocumentNumber, reading.Nationality, reading.ExpiryDate),
        };
}

public sealed class VerificationCaseDto
{
    public Guid BookingId { get; set; }

    public Guid PropertyId { get; set; }

    public string PropertyName { get; set; } = string.Empty;

    public string GuestName { get; set; } = string.Empty;

    public DateTime CheckInDate { get; set; }

    public DateTime CheckOutDate { get; set; }

    public string? Outcome { get; set; }

    public bool CanDecide { get; set; }

    public VerificationDocumentDto Prefill { get; set; } = new();

    public IReadOnlyList<IdentityEvidenceItemDto> Evidence { get; set; } = [];

    public IReadOnlyList<string> Methods { get; set; } = IdentityVerificationMethods.Manual;

    public DocumentComparisonDto? Comparison { get; set; }

    public static VerificationCaseDto From(WorkbenchCase item) => new()
    {
        BookingId = item.BookingId,
        PropertyId = item.PropertyId,
        PropertyName = item.PropertyName,
        GuestName = item.GuestName,
        CheckInDate = item.CheckInDate,
        CheckOutDate = item.CheckOutDate,
        Outcome = PendingVerificationDto.ShadowOutcomeCode(item.Outcome) ?? (item.Outcome is null ? null : "reject"),
        CanDecide = item.CanDecide,
        Prefill = VerificationDocumentDto.From(item.Prefill) ?? new(),
        Evidence = item.Evidence.Select(IdentityEvidenceItemDto.From).ToList(),
        Comparison = DocumentComparisonDto.From(item.DocumentCheck, item.Reading),
    };
}

public sealed class VerificationWorkbenchDecisionRequest
{
    public bool Approve { get; set; }

    [MaxLength(40)]
    public string? Method { get; set; }

    [MaxLength(IdentityOperatorWorkbench.NoteMaxLength)]
    public string? Note { get; set; }

    public VerificationDocumentDto? Document { get; set; }

    public bool SendAccessCode { get; set; } = true;
}

public sealed class AccessCodeDeliveryDto
{
    public string Status { get; set; } = string.Empty;

    public IReadOnlyList<string> Channels { get; set; } = [];

    public static AccessCodeDeliveryDto? From(AccessCodeDeliveryResult? result) =>
        result is null ? null : new() { Status = result.Status, Channels = result.Channels };
}

public sealed class VerificationWorkbenchDecisionDto
{
    public string Outcome { get; set; } = string.Empty;

    public AccessCodeDeliveryDto? AccessCode { get; set; }
}

public sealed class AccessCodeRevealDto
{
    public string Code { get; set; } = string.Empty;
}

public sealed class VerificationWhatsAppEvidenceRequest
{
    [Required]
    public Guid ThreadId { get; set; }

    [Required]
    public Guid MessageId { get; set; }

    [Required]
    [MaxLength(20)]
    public string Kind { get; set; } = string.Empty;
}

public sealed class WhatsAppEvidenceCandidateDto
{
    public Guid ThreadId { get; set; }

    public Guid MessageId { get; set; }

    public DateTime ReceivedAt { get; set; }

    public string MediaKind { get; set; } = string.Empty;

    public string? ContentType { get; set; }

    public static WhatsAppEvidenceCandidateDto From(WhatsAppEvidenceCandidate item) => new()
    {
        ThreadId = item.ThreadId,
        MessageId = item.MessageId,
        ReceivedAt = item.ReceivedAt,
        MediaKind = item.MediaKind,
        ContentType = item.ContentType,
    };
}

public sealed class VerificationReopenRequest
{
    [MaxLength(IdentityOperatorWorkbench.NoteMaxLength)]
    public string? Note { get; set; }
}

public sealed class VerificationGuestMessageRequest
{
    [Required]
    [MaxLength(IdentityOperatorWorkbench.MessageMaxLength)]
    public string Text { get; set; } = string.Empty;
}

public sealed class VerificationGuestMessageDto
{
    public IReadOnlyList<string> Channels { get; set; } = [];
}

public sealed class NewPhotoRequestedDto
{
    public string? Link { get; set; }

    public IReadOnlyList<string> Channels { get; set; } = [];
}

public sealed class IdentityRegisterEvidenceDto
{
    public string Kind { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public DateTime AddedAt { get; set; }
}

public sealed class IdentityRegisterEntryDto
{
    public Guid Id { get; set; }

    public long Sequence { get; set; }

    public Guid BookingId { get; set; }

    public Guid PropertyId { get; set; }

    public string? PropertyName { get; set; }

    public string Action { get; set; } = string.Empty;

    public string? Method { get; set; }

    public string? ActorName { get; set; }

    public string? GuestName { get; set; }

    public string? Note { get; set; }

    public VerificationDocumentDto? Document { get; set; }

    public IReadOnlyList<IdentityRegisterEvidenceDto> Evidence { get; set; } = [];

    public IReadOnlyList<string> Channels { get; set; } = [];

    public DateTime CreatedAt { get; set; }

    public string EntryHash { get; set; } = string.Empty;

    public bool PayloadIntact { get; set; }

    public static IdentityRegisterEntryDto From(IdentityRegisterRow row) => new()
    {
        Id = row.Id,
        Sequence = row.Sequence,
        BookingId = row.BookingId,
        PropertyId = row.PropertyId,
        PropertyName = row.PropertyName,
        Action = row.Action,
        Method = row.Method,
        ActorName = row.Payload?.ActorName,
        GuestName = row.Payload?.GuestName,
        Note = row.Payload?.Note,
        Document = VerificationDocumentDto.From(row.Payload?.Document),
        Evidence = row.Payload?.Evidence.Select(e => new IdentityRegisterEvidenceDto
        {
            Kind = e.Kind,
            Source = e.Source,
            Sha256 = e.Sha256,
            AddedAt = e.AddedAt,
        }).ToList() ?? [],
        Channels = row.Payload?.Channels ?? [],
        CreatedAt = row.CreatedAt,
        EntryHash = row.EntryHash,
        PayloadIntact = row.PayloadIntact,
    };
}

public sealed class IdentityRegisterChainDto
{
    public bool Intact { get; set; }

    public long Entries { get; set; }

    public long? FirstBrokenSequence { get; set; }
}

public sealed class IdentityRegisterPageDto
{
    public IReadOnlyList<IdentityRegisterEntryDto> Items { get; set; } = [];

    public int TotalCount { get; set; }

    public int Page { get; set; }

    public int PageSize { get; set; }

    public IdentityRegisterChainDto Chain { get; set; } = new();

    public static IdentityRegisterPageDto From(IdentityRegisterPage page) => new()
    {
        Items = page.Items.Select(IdentityRegisterEntryDto.From).ToList(),
        TotalCount = page.TotalCount,
        Page = page.Page,
        PageSize = page.PageSize,
        Chain = new IdentityRegisterChainDto
        {
            Intact = page.Chain.Intact,
            Entries = page.Chain.Entries,
            FirstBrokenSequence = page.Chain.FirstBrokenSequence,
        },
    };
}
