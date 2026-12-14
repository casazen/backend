using System.ComponentModel.DataAnnotations.Schema;
using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Entities;

[Table("SeoContentRevisions")]
public class SeoContentRevision
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PageId { get; set; }

    public SeoContentPage Page { get; set; } = null!;

    [Required]
    public string BodyHtml { get; set; } = string.Empty;

    public AiModelTier AiModelTier { get; set; } = AiModelTier.Economy;

    public int PromptTokens { get; set; }

    public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;

    [Required, MaxLength(100)]
    public string SourceDataVersion { get; set; } = string.Empty;

    public SeoContentStatus ContentStatus { get; set; } = SeoContentStatus.Generated;

    [MaxLength(40)]
    public string? PromptVersion { get; set; }
}

[Table("SeoContentReviewEvents")]
public class SeoContentReviewEvent
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PageId { get; set; }

    public Guid? RevisionId { get; set; }

    public SeoReviewAction Action { get; set; }

    [Required, MaxLength(200)]
    public string ActorUserId { get; set; } = string.Empty;

    public DateTime OccurredAt { get; set; } = DateTime.UtcNow;

    public bool CounselApproved { get; set; }

    [MaxLength(1000)]
    public string? Note { get; set; }
}
