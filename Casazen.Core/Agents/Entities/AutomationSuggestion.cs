using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AutomationSuggestion : ITenantOwned
{
    public const string SignatureIndexName = "UIX_AutomationSuggestions_OrgId_UserId_Signature";
    public const int SignatureLength = 64;
    public const int CodeMaxLength = 80;
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string ActionCode { get; set; } = string.Empty;
    public Guid? PropertyId { get; set; }
    public int Count { get; set; }
    public int WindowDays { get; set; }
    public decimal Consistency { get; set; }
    public string DetailJson { get; set; } = "{}";
    public AutomationSuggestionStatus Status { get; set; } = AutomationSuggestionStatus.Proposed;
    public DateTime? SnoozedUntil { get; set; }
    public DateTime? NotifiedAt { get; set; }
    public Guid? FlowId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
