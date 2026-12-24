using Casazen.Core.Multitenancy;
using Casazen.Core.Routines.Enums;

namespace Casazen.Core.Routines.Entities;

public class HostAutomationRun : ITenantOwned
{
    public const string KeyIndexName = "UIX_HostAutomationRuns_OrgId_Kind_Key";
    public const int KeyMaxLength = 120;
    public const int CodeMaxLength = 64;
    public const int ReasonsMaxLength = 400;
    public const int TextMaxLength = 1200;
    public const int UserIdMaxLength = 255;
    public const int MaxAttempts = 3;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid? PropertyId { get; set; }
    public HostAutomationKind Kind { get; set; }
    public Guid SubjectId { get; set; }
    public Guid? BookingId { get; set; }

    // The work itself, not the attempt: the same stay on the same arrival day is never written to twice.
    public string Key { get; set; } = string.Empty;

    public HostAutomationOutcome Outcome { get; set; }
    public string Code { get; set; } = string.Empty;
    public bool Recommended { get; set; }
    public string Reasons { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? RequestedByUserId { get; set; }
    public int Attempts { get; set; } = 1;
    public DateTime CreatedAt { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}
