using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentFlowDependency : ITenantOwned
{
    public const string FunctionIndexName = "IX_AgentFlowDependencies_FunctionName_FunctionVersion";
    public const int FunctionNameMaxLength = 120;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowId { get; set; }
    public Guid FlowVersionId { get; set; }
    public string FunctionName { get; set; } = string.Empty;
    public int FunctionVersion { get; set; }
}
