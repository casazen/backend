using Casazen.Core.Identity;
using Casazen.Core.Services;
using Casazen.Infrastructure.Identity;

namespace Casazen.Web.DTOs.Verification;

public sealed class IdentityEvidenceItemDto
{
    public Guid Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public string Source { get; set; } = IdentityEvidenceSources.CheckIn;

    public string? Sha256 { get; set; }

    public string? ContentType { get; set; }

    public static IdentityEvidenceItemDto From(IdentityEvidenceItem item) => new()
    {
        Id = item.Id,
        Kind = IdentityEvidenceKinds.Code(item.Kind),
        CreatedAt = item.CreatedAt,
        ExpiresAt = item.ExpiresAt,
        Source = item.Source ?? IdentityEvidenceSources.CheckIn,
        Sha256 = item.ContentSha256,
        ContentType = item.ContentType,
    };
}

public sealed class PendingEvidenceDto
{
    public int Count { get; set; }

    public DateTime ExpiresAt { get; set; }

    public static PendingEvidenceDto? From(PendingEvidenceSummary? summary) =>
        summary is null ? null : new PendingEvidenceDto { Count = summary.Count, ExpiresAt = summary.ExpiresAt };
}
