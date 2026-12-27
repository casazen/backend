namespace Casazen.Core.Agents.Enums;

/// <summary>Why a flow leaves the person who ran it.</summary>
public enum AgentOwnerLoss
{
    /// <summary>The person is no longer in the team.</summary>
    Left,

    /// <summary>The person is still in the team and may no longer run the flow where it works.</summary>
    NoAccess,
}
