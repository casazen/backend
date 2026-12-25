using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

/// <summary>
/// What an organization accepted and switched on when it asked the Builder for something, and how the first draft was not what it wanted. It is kept without the names and the contacts
/// of anybody, and it is trusted only while its flow is on in the version that was accepted.
/// </summary>
public class AgentBuilderExperience : ITenantOwned
{
    public const string FlowIndexName = "IX_AgentBuilderExperiences_OrgId_FlowId";
    public const int UserIdMaxLength = 128;
    public const int CodesMaxLength = 1_000;

    // Like the lessons of the flows: the habits it speaks of are worth something for a year.
    public const int RetentionDays = 365;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowId { get; set; }

    /// <summary>The version of the flow that was accepted.</summary>
    public int Version { get; set; }

    public string? UserId { get; set; }
    public string Asked { get; set; } = string.Empty;

    /// <summary><c>null</c> when only how the draft was corrected is worth keeping.</summary>
    public string? PlanJson { get; set; }

    public string Functions { get; set; } = string.Empty;
    public string Corrections { get; set; } = string.Empty;
    public string Refused { get; set; } = string.Empty;
    public int Tokens { get; set; }
    public DateTime CreatedAt { get; set; }
}
