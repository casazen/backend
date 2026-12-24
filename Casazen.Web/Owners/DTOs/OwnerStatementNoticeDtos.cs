using System.ComponentModel.DataAnnotations;
using Casazen.Core.Services;

namespace Casazen.Web.Owners.DTOs;

public sealed class ResendOwnerStatementNoticeRequest
{
    [MaxLength(1000)]
    public string? Message { get; set; }
}

public sealed record OwnerStatementNoticeResultDto(string Outcome)
{
    public static OwnerStatementNoticeResultDto From(OwnerStatementNoticeOutcome outcome) => new(outcome switch
    {
        OwnerStatementNoticeOutcome.Sent => "sent",
        OwnerStatementNoticeOutcome.AlreadySent => "alreadySent",
        OwnerStatementNoticeOutcome.NoRecipients => "noRecipients",
        _ => "failed",
    });
}
