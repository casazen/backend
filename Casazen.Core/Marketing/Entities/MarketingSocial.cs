using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Entities;

// The Meta callbacks name only the app-scoped id of the person who granted the access, in no org: they find the connections by it.
[Index(nameof(ExternalUserId))]
public class MarketingSocialConnection : ITenantOwned
{
    [Key]
    public Guid OrgId { get; set; }
    [MaxLength(40)] public string Provider { get; set; } = string.Empty;
    // A credential (the Ayrshare profile key or the Meta Page token): whoever holds it posts on the host's pages, so it is encrypted at rest
    // (EncryptedColumns).
    [MaxLength(2000)] public string ProfileKey { get; set; } = string.Empty;
    [MaxLength(200)] public string? ProviderRef { get; set; }
    [Column(TypeName = "jsonb")]
    public string AccountsJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
    public DateTime? CheckedAt { get; set; }
    [MaxLength(64)] public string? InstagramAccountId { get; set; }
    [MaxLength(64)] public string? ExternalUserId { get; set; }
    [MaxLength(500)] public string? Scopes { get; set; }
    // Null: the token does not expire (a Page token obtained from a long-lived user token).
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime? ReconnectRequiredAt { get; set; }
    [MaxLength(100)] public string? LastError { get; set; }
    [MaxLength(128)] public string? ConnectedBy { get; set; }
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
    public Guid? PropertyId { get; set; }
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
    // Frozen at the first run, so a change of provider never publishes the same post twice; null on the posts made before.
    [MaxLength(40)] public string? Provider { get; set; }
    [MaxLength(2000)] public string? Link { get; set; }
    // Meta has no idempotency key: a checkpoint per network, written before and after the call that publishes, lets a new run reconcile
    // instead of posting again. Never shown to the host.
    [Column(TypeName = "jsonb")]
    public string ProgressJson { get; set; } = "{}";
}

// The OAuth state and then the Page to choose of one person's connection in progress. Only the hash of the state is kept, and the long-lived user
// token (encrypted at rest, EncryptedColumns) lives only until the Page is chosen or the session expires.
[Index(nameof(OrgId), nameof(UserId), IsUnique = true)]
public class MarketingSocialLinkSession : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    [MaxLength(255)] public string UserId { get; set; } = string.Empty;
    [MaxLength(40)] public string Provider { get; set; } = "meta";
    [MaxLength(64)] public string? StateHash { get; set; }
    [MaxLength(500)] public string RedirectUri { get; set; } = string.Empty;
    [MaxLength(2000)] public string? UserToken { get; set; }
    [MaxLength(64)] public string? ExternalUserId { get; set; }
    [Column(TypeName = "jsonb")]
    public string CandidatesJson { get; set; } = "[]";
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }

    // The «Pubblica» that found no valid connection: it runs once by itself when the Page is chosen, so the host never presses it twice.
    public Guid? PendingAssetId { get; set; }
    [MaxLength(200)] public string? PendingPlatforms { get; set; }
    public DateTime? PendingScheduledAt { get; set; }
    // An app-relative path checked against an allow-list: never a URL from the client.
    [MaxLength(500)] public string? ReturnPath { get; set; }
    // Set by the one run that claims the pending publish; a repeated completion reads the stored outcome instead of publishing again.
    public DateTime? PendingRunAt { get; set; }
    [Column(TypeName = "jsonb")]
    public string? ResultJson { get; set; }
    public DateTime? CompletedAt { get; set; }
}

// A data deletion request made by Meta on behalf of a person: in no org, and without the Meta user id, which travels only as the argument of the job.
[Index(nameof(ConfirmationCode), IsUnique = true)]
public class MetaDataDeletionRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [MaxLength(32)] public string ConfirmationCode { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int ConnectionsRemoved { get; set; }
}
