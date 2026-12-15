using System.ComponentModel.DataAnnotations;

namespace Casazen.Web.DTOs.ApprovalQueue;

public class EditApprovalItemDto
{
    [MaxLength(100_000)]
    public string? Text { get; set; }

    // For a campaign: "text" when the body is what the host typed in a plain box, so the server lays it out as at the creation; "html" or
    // nothing when it is the e-mail's HTML.
    public string? BodyFormat { get; set; }
}

public class RejectApprovalItemDto
{
    [MaxLength(5000)]
    public string? Reason { get; set; }
}
