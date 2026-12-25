using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentFlow : ITenantOwned
{
    public const string NameIndexName = "UIX_AgentFlows_OrgId_Name";
    public const int NameMaxLength = 120;
    public const int UserIdMaxLength = 255;
    public const int CodeMaxLength = 80;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public string Name { get; set; } = string.Empty;

    // The name folded for the comparison, so «Pulizie» and «pulizie » are one name for the unique index too.
    public string NormalizedName { get; set; } = string.Empty;

    public AgentFlowStatus Status { get; set; } = AgentFlowStatus.Draft;
    public string? AttentionCode { get; set; }
    public int ActiveVersion { get; set; }
    public int LastVersion { get; set; }
    public AgentAutonomy Autonomy { get; set; } = AgentAutonomy.Ask;
    public decimal? MaxAmount { get; set; }

    // Null means every property the owner of the flow reaches, today and tomorrow; a list never grows by itself.
    public Guid[]? PropertyIds { get; set; }

    public string CreatedByUserId { get; set; } = string.Empty;
    public string OwnerUserId { get; set; } = string.Empty;
    public Guid? RoutineId { get; set; }
    public string? BuiltinKey { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // Kept after the removal: the jobs already done stay readable with the name of the flow.
    public DateTime? DeletedAt { get; set; }

    public uint RowVersion { get; set; }

    public static string NormalizeName(string name) => name.Trim().ToUpperInvariant();
}
