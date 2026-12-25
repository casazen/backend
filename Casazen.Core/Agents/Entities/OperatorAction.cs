using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class OperatorAction : ITenantOwned
{
    public const string RecentIndexName = "IX_OperatorActions_OrgId_UserId_OccurredAt";
    public const int CodeMaxLength = 80;
    public const int SubjectTypeMaxLength = 40;
    public const int MomentMaxLength = 60;
    public const int ConditionsMaxLength = 400;
    public const int UserIdMaxLength = 255;
    public const int RetentionDays = 90;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ActionCode { get; set; } = string.Empty;
    public string SubjectType { get; set; } = string.Empty;
    public Guid? PropertyId { get; set; }
    public string? Moment { get; set; }

    // Codes only («guest.arrival.after21»), never what the person wrote.
    public string? Conditions { get; set; }

    public DateTime OccurredAt { get; set; }
}
