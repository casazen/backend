using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class PortalConnection : ITenantOwned
{
    public const string PortalIndexName = "IX_PortalConnections_OrgId_PortalKey";
    public const int PortalKeyMaxLength = 80;
    public const int LabelMaxLength = 120;
    public const int CodeMaxLength = 80;
    public const int UserIdMaxLength = 255;
    public const int ConsentVersionMaxLength = 40;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public string PortalKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public Guid[]? PropertyIds { get; set; }
    public PortalAccessKind AccessKind { get; set; }
    public PortalConnectionStatus Status { get; set; } = PortalConnectionStatus.Draft;
    public string? SecretCipher { get; set; }
    public string? SessionCipher { get; set; }
    public DateTime? SessionExpiresAt { get; set; }

    // The person the identity belongs to: only this person can consent to its automatic use.
    public string? HolderUserId { get; set; }

    public string? ConsentTextVersion { get; set; }
    public DateTime? ConsentAt { get; set; }
    public string[] AllowedOperations { get; set; } = [];
    public DateTime? LastCheckAt { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTime? NextNeededAt { get; set; }
    public string CreatedByUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public uint RowVersion { get; set; }
}
