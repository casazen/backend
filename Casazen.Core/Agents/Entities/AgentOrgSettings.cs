using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

// An organization with no row follows these values; the row is written only when an administrator saves the rules.
public class AgentOrgSettings : ITenantOwned
{
    public const string OrgIndexName = "UIX_AgentOrgSettings_OrgId";
    public const decimal DefaultMaxAmountValue = 60m;
    public const decimal HighestMaxAmount = 100_000m;
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public AgentAutonomy DefaultAutonomy { get; set; } = AgentAutonomy.Ask;
    public decimal DefaultMaxAmount { get; set; } = DefaultMaxAmountValue;
    public bool MemoryEnabled { get; set; } = true;
    public bool ImprovementsEnabled { get; set; } = true;
    public bool SuggestionsEnabled { get; set; } = true;
    public string? UpdatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
