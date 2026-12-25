using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

// The code is for the staff only: no answer of the API to a host carries it.
public class AgentScript : ITenantOwned
{
    public const string StepIndexName = "UIX_AgentScripts_FlowVersionId_StepKey";
    public const int StepKeyMaxLength = 60;
    public const int HashLength = 64;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowVersionId { get; set; }
    public string StepKey { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Explanation { get; set; } = string.Empty;
    public string[] AllowedFunctions { get; set; } = [];
    public string Hash { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
