using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

/// <summary>
/// What a request taught without becoming a flow: the answer to a question of the Builder, or a solution the organization did not want. The words are the ones of a member of the
/// organization, without the names and the contacts of anybody. What guests and suppliers write never ends up here.
/// </summary>
public class AgentBuilderSignal : ITenantOwned
{
    public const string SolutionIndexName = "IX_AgentBuilderSignals_OrgId_Kind_Solution";
    public const int SolutionMaxLength = 500;
    public const int TopicMaxLength = 20;
    public const int RetentionDays = AgentBuilderExperience.RetentionDays;

    /// <summary>For a refused draft the one of its request: the same request says no only once.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public AgentBuilderSignalKind Kind { get; set; }
    public string? UserId { get; set; }
    public string Functions { get; set; } = string.Empty;

    /// <summary>The kinds of the steps, the functions and the starts of a draft, in codes. Empty for an answer.</summary>
    public string Solution { get; set; } = string.Empty;

    /// <summary>What the question asked for: a house, a supplier, an amount or words.</summary>
    public string Topic { get; set; } = string.Empty;

    public string? Question { get; set; }
    public string? Answer { get; set; }

    /// <summary>The house or the supplier that was chosen, whose name is never kept.</summary>
    public Guid? SubjectId { get; set; }

    public DateTime CreatedAt { get; set; }
}
