using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Entities;

public class MarketingStudioSettings : ITenantOwned
{
    [Key]
    public Guid OrgId { get; set; }
    public int MonthlyEmailLimit { get; set; } = 2;
    public int LoyalStays { get; set; } = 3;
    public int LostMonths { get; set; } = 24;
    public string Voice { get; set; } = string.Empty;
    [Column(TypeName = "jsonb")]
    public string PropertyNotesJson { get; set; } = "{}";
    [Column(TypeName = "jsonb")]
    public string PropertyUrlsJson { get; set; } = "{}";
    [Column(TypeName = "jsonb")]
    public string NewsletterJson { get; set; } = "{}";
    public DateTime? NextNewsletterAt { get; set; }
    public DateTime? NextEventSearchAt { get; set; }
}

[Index(nameof(OrgId), nameof(Occurrence), IsUnique = true)]
[Index(nameof(OrgId), nameof(PropertyId), nameof(CreatedAt))]
public class MarketingAsset : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    // No property: a content about all the homes of the org, which only who reaches the whole org sees and edits.
    public Guid? PropertyId { get; set; }
    // Null: the home of PropertyId, or all the homes without it. MarketingSubjectKinds.Brand: an event or the host's brand, never a home.
    [MaxLength(Casazen.Core.Marketing.MarketingSubjectKinds.MaxLength)] public string? SubjectKind { get; set; }
    // A social post or an ad is public: it has a group only when the host picked one to shape the message.
    public Guid? SegmentId { get; set; }
    public string? Occurrence { get; set; }
    public Guid? CampaignId { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Keywords { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
    public string Budget { get; set; } = string.Empty;
    public string? Destination { get; set; }
    public bool ExternalDestination { get; set; }
    [Column(TypeName = "jsonb")]
    public string? SourceEventJson { get; set; }
    public DateTime? DismissedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public int Clicks { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [Column(TypeName = "jsonb")]
    public string? ContentJson { get; set; }
    public int Revision { get; set; }
    public DateTime? UpdatedAt { get; set; }
    [MaxLength(80)] public string? TemplateKey { get; set; }
}

[Index(nameof(AssetId), nameof(Number), IsUnique = true)]
public class MarketingAssetRevision : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid AssetId { get; set; }
    public int Number { get; set; }
    [MaxLength(20)] public string Source { get; set; } = string.Empty;
    [MaxLength(1000)] public string? Instruction { get; set; }
    [MaxLength(200)] public string Subject { get; set; } = string.Empty;
    [Column(TypeName = "jsonb")]
    public string ContentJson { get; set; } = "{}";
    [MaxLength(128)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

[Index(nameof(Locality), nameof(From), nameof(To), IsUnique = true)]
public class MarketingEventSearch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Locality { get; set; } = string.Empty;
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public DateTime CheckedAt { get; set; }
    [Column(TypeName = "jsonb")]
    public string EventsJson { get; set; } = "[]";
}

[PrimaryKey(nameof(OrgId), nameof(Month))]
[Table("MarketingAiUsage")]
public sealed class MarketingAiUsage : ITenantOwned
{
    public Guid OrgId { get; set; }
    public DateOnly Month { get; set; }
    public int Requests { get; set; }
}