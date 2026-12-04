using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Entities;

public class MarketingSocialConnection : ITenantOwned
{
    [Key]
    public Guid OrgId { get; set; }
    [MaxLength(40)] public string Provider { get; set; } = string.Empty;
    // A credential: whoever holds it posts on the host's pages, so it is encrypted at rest (EncryptedColumns).
    [MaxLength(2000)] public string ProfileKey { get; set; } = string.Empty;
    [MaxLength(200)] public string? ProviderRef { get; set; }
    [Column(TypeName = "jsonb")]
    public string AccountsJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
    public DateTime? CheckedAt { get; set; }
}

public enum SocialPostStatus
{
    Scheduled,
    Publishing,
    Published,
    PartiallyPublished,
    Failed,
    Cancelled,
}

[Index(nameof(OrgId), nameof(AssetId), nameof(CreatedAt))]
public class MarketingSocialPost : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid AssetId { get; set; }
    public Guid PropertyId { get; set; }
    [MaxLength(200)] public string Platforms { get; set; } = string.Empty;
    // A cancellation and the job that publishes may meet: the status changes only from the value read, so the post leaves once or not at all.
    [ConcurrencyCheck]
    public SocialPostStatus Status { get; set; }
    public string Caption { get; set; } = string.Empty;
    [Column(TypeName = "jsonb")]
    public string MediaUrlsJson { get; set; } = "[]";
    public DateTime? ScheduledAt { get; set; }
    public DateTime? PublishedAt { get; set; }
    [MaxLength(200)] public string? ProviderPostId { get; set; }
    [Column(TypeName = "jsonb")]
    public string ResultsJson { get; set; } = "[]";
    [MaxLength(200)] public string? Error { get; set; }
    [MaxLength(128)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}
