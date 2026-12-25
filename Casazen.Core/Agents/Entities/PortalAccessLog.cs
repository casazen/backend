using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class PortalAccessLog : ITenantOwned
{
    public const string ConnectionIndexName = "IX_PortalAccessLogs_ConnectionId_At";
    public const int CodeMaxLength = 80;
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid? RunId { get; set; }
    public string? UserId { get; set; }
    public PortalAccessLogKind Kind { get; set; }
    public PortalAccessOutcome Outcome { get; set; }
    public string? ReasonCode { get; set; }
    public DateTime At { get; set; }
}
