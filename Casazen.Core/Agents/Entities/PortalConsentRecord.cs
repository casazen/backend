using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

/// <summary>
/// One yes of a person to the use of their credentials or of their identity on a site, or the end of it. It is only added: CasaZen has to be able to show who allowed what, with which
/// words and until when, also after the connection is gone. It holds no secret and no name.
/// </summary>
public class PortalConsentRecord : ITenantOwned
{
    public const string PersonIndexName = "IX_PortalConsentRecords_ConnectionId_UserId_At";

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }

    // Not a reference: the connection may be deleted, the proof stays.
    public Guid ConnectionId { get; set; }

    public string PortalKey { get; set; } = string.Empty;
    public PortalAccessKind AccessKind { get; set; }

    /// <summary>Whose consent it is.</summary>
    public string UserId { get; set; } = string.Empty;

    public PortalConsentAct Act { get; set; }

    /// <summary>The words they agreed to: one of <see cref="Portals.PortalConsent.Texts"/>.</summary>
    public string TextVersion { get; set; } = string.Empty;

    /// <summary>Who ended it, when it was not the person. <c>null</c> also when it ended because they left the organization.</summary>
    public string? EndedByUserId { get; set; }

    public DateTime At { get; set; }
}
