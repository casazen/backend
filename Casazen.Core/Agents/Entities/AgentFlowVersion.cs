using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentFlowVersion : ITenantOwned
{
    public const string NumberIndexName = "UIX_AgentFlowVersions_FlowId_Number";
    public const int ReasonMaxLength = 300;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowId { get; set; }
    public int Number { get; set; }
    public int Schema { get; set; }
    public string Goal { get; set; } = string.Empty;
    public string DefinitionJson { get; set; } = string.Empty;
    public AgentVersionAuthor Author { get; set; }
    public string? AuthorUserId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
