using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Entities;

/// <summary>A problem of the engine the platform staff has to know about. It stays open while the problem lasts and closes by itself.</summary>
public class AgentAlert
{
    public const string OpenIndexName = "UIX_AgentAlerts_Kind_Open";

    public Guid Id { get; set; } = Guid.NewGuid();
    public AgentAlertKind Kind { get; set; }
    public DateTime OpenedAt { get; set; }
    public DateTime LastAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public int Count { get; set; }
}
