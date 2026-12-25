using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentTestCase : ITenantOwned
{
    public const int LabelMaxLength = 200;
    public const int SubjectTypeMaxLength = 40;
    public const int ExpectedMaxLength = 40;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid? FlowId { get; set; }
    public string Label { get; set; } = string.Empty;
    public string FactsJson { get; set; } = "{}";
    public string ExpectedOutcome { get; set; } = string.Empty;
    public AgentTestCaseOrigin Origin { get; set; }

    // Where the facts come from, so the erasure of a guest finds the cases of its stays.
    public string? SourceSubjectType { get; set; }
    public Guid? SourceSubjectId { get; set; }
    public Guid? SourceBookingId { get; set; }

    // A case that helped to write a candidate never judges it.
    public bool HeldOut { get; set; }

    public DateTime CreatedAt { get; set; }
}
