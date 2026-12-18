using Casazen.Core.Authorization;

namespace Casazen.Core.Identity.Contracts;

public interface IIdentityVerificationRegister
{
    // Joins the caller's transaction when there is one, so the entry commits with the decision it records.
    Task<Guid> AppendAsync(IdentityRegisterAppend entry, CancellationToken ct);

    Task<IdentityRegisterPage> ListAsync(HostScope scope, IdentityRegisterQuery query, CancellationToken ct);

    Task<IdentityRegisterChainCheck> VerifyChainAsync(Guid orgId, CancellationToken ct);
}

public static class IdentityRegisterActions
{
    public const string Approved = "approved";
    public const string AutoApproved = "auto_approved";
    public const string Rejected = "rejected";
    public const string Reopened = "reopened";
    public const string NewPhotoRequested = "new_photo_requested";
    public const string VideoCallProposed = "video_call_proposed";
    public const string GuestMessaged = "guest_messaged";
    public const string EvidenceAdded = "evidence_added";
    public const string AccessCodeSent = "access_code_sent";
    public const string AccessCodeShown = "access_code_shown";

    public static IReadOnlyList<string> All { get; } =
        [Approved, AutoApproved, Rejected, Reopened, NewPhotoRequested, VideoCallProposed, GuestMessaged, EvidenceAdded, AccessCodeSent, AccessCodeShown];
}

public static class IdentityVerificationMethods
{
    public const string Automatic = "automatic";
    public const string OnlineReview = "online_review";
    public const string InPerson = "in_person";
    public const string VideoCall = "video_call";
    public const string Chat = "chat";
    public const string WhatsApp = "whatsapp";
    public const string Email = "email";
    public const string Other = "other";

    // A video call is no longer offered for a new decision: the operator reaches the guest in the CasaZen chat or on WhatsApp. Earlier entries
    // keep video_call in the register.
    public static IReadOnlyList<string> Manual { get; } = [OnlineReview, InPerson, Chat, WhatsApp, Email, Other];
}

public sealed record IdentityRegisterDocument(
    string? FirstName,
    string? LastName,
    DateOnly? BirthDate,
    string? Nationality,
    string? DocumentType,
    string? DocumentNumber,
    string? IssuingCountry,
    string? IssuePlace,
    DateOnly? ExpiryDate)
{
    public bool IsIdentifying =>
        !string.IsNullOrWhiteSpace(FirstName) && !string.IsNullOrWhiteSpace(LastName)
        && !string.IsNullOrWhiteSpace(DocumentType) && !string.IsNullOrWhiteSpace(DocumentNumber);
}

public sealed record IdentityRegisterEvidence(string Kind, string Source, string Sha256, DateTime AddedAt);

public sealed record IdentityRegisterPayload(
    string? GuestName,
    string? ActorName,
    string? Note,
    IdentityRegisterDocument? Document,
    IReadOnlyList<IdentityRegisterEvidence> Evidence,
    IReadOnlyList<string> Channels)
{
    public static IdentityRegisterPayload Empty(string? guestName) => new(guestName, null, null, null, [], []);
}

public sealed record IdentityRegisterAppend(
    Guid OrgId,
    Guid BookingId,
    Guid PropertyId,
    string Action,
    string? Method,
    string? ActorUserId,
    IdentityRegisterPayload Payload,
    DateTime CreatedAt);

public sealed record IdentityRegisterQuery(
    Guid? BookingId,
    Guid? PropertyId,
    DateTime? FromUtc,
    DateTime? ToUtc,
    string? Action,
    int Page,
    int PageSize)
{
    public const int MaxPageSize = 200;
    public const int ExportLimit = 10_000;
}

public sealed record IdentityRegisterRow(
    Guid Id,
    long Sequence,
    Guid BookingId,
    Guid PropertyId,
    string? PropertyName,
    string Action,
    string? Method,
    string? ActorUserId,
    DateTime CreatedAt,
    IdentityRegisterPayload? Payload,
    string EntryHash,
    bool PayloadIntact);

public sealed record IdentityRegisterChainCheck(bool Intact, long Entries, long? FirstBrokenSequence);

public sealed record IdentityRegisterPage(
    IReadOnlyList<IdentityRegisterRow> Items,
    int TotalCount,
    int Page,
    int PageSize,
    IdentityRegisterChainCheck Chain);
