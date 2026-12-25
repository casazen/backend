using System.Text.Json.Serialization;
using Casazen.Core.Entities;

namespace Casazen.Web.DTOs.ApprovalQueue;

public class ApprovalQueueItemDto
{
    public Guid Id { get; set; }
    public string ItemType { get; set; } = string.Empty;
    public Guid ItemId { get; set; }

    public string ContentText { get; set; } = string.Empty;
    public string? ContentVersion { get; set; }
    public bool IsAiGenerated { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? ApprovedByUserId { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }

    public Guid? PropertyId { get; set; }

    public string? OriginAction { get; set; }

    public string OriginActionStatus { get; set; } = string.Empty;

    /// <summary>The code of the last failure of the action (<c>Failed</c>); <c>null</c> otherwise.</summary>
    public string? OriginActionError { get; set; }

    public DateTime? OriginActionExecutedAt { get; set; }

    public string? OriginActionResult { get; set; }

    public decimal? ConfidenceScore { get; set; }

    public string? SituationCode { get; set; }

    public string? ThreadKey { get; set; }

    public string? EditedContentText { get; set; }

    public DateTime? EditedAt { get; set; }

    public string? RejectionReason { get; set; }

    // The content studio is the editor of a campaign made from a studio e-mail: set only while the studio is on and the caller reaches the content.
    public Guid? StudioAssetId { get; set; }

    /// <summary>Who asks, on the items of the agents only: <c>flow</c> or <c>assistant</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; set; }

    public static ApprovalQueueItemDto From(ApprovalQueueItem item, string? actionResult = null, Guid? studioAssetId = null, string? source = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        return new ApprovalQueueItemDto
        {
            Id = item.Id,
            ItemType = item.ItemType,
            ItemId = item.ItemId,
            ContentText = item.ContentText,
            ContentVersion = item.ContentVersion,
            IsAiGenerated = item.IsAiGenerated,
            Status = item.Status.ToString(),
            ApprovedByUserId = item.ApprovedByUserId,
            ApprovedAt = item.ApprovedAt,
            CreatedAt = item.CreatedAt,
            ExpiresAt = item.ExpiresAt,
            PropertyId = item.PropertyId,
            OriginAction = item.OriginAction,
            OriginActionStatus = item.OriginActionStatus.ToString(),
            OriginActionError = item.OriginActionError,
            OriginActionExecutedAt = item.OriginActionExecutedAt,
            OriginActionResult = actionResult,
            ConfidenceScore = item.ConfidenceScore,
            SituationCode = item.SituationCode,
            ThreadKey = item.ThreadKey,
            EditedContentText = item.EditedContentText,
            EditedAt = item.EditedAt,
            RejectionReason = item.RejectionReason,
            StudioAssetId = studioAssetId,
            Source = source,
        };
    }
}
