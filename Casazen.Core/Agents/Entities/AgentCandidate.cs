using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentCandidate : ITenantOwned
{
    public const string FlowIndexName = "IX_AgentCandidates_OrgId_FlowId_Status";
    public const int SignatureLength = 64;
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowId { get; set; }

    // It can be applied only while this version is still the active one.
    public int BaseVersion { get; set; }

    public string? Signature { get; set; }
    public string DefinitionJson { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string ResultsJson { get; set; } = "{}";
    public AgentCandidateStatus Status { get; set; } = AgentCandidateStatus.Draft;
    public int? AppliedVersion { get; set; }
    public DateTime? ObserveUntil { get; set; }
    public string? DecidedByUserId { get; set; }
    public DateTime? DecidedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
