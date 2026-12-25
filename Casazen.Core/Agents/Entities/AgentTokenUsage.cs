using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentTokenUsage : ITenantOwned
{
    public const string PeriodIndexName = "UIX_AgentTokenUsages_OrgId_Period_Purpose";
    public const int PurposeMaxLength = 40;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public DateOnly Period { get; set; }
    public string Purpose { get; set; } = string.Empty;
    public long Tokens { get; set; }
}
