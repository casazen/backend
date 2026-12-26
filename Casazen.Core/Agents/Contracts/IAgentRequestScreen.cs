using System.Text.Json;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The door and the screen of the Builder, as a person of an organization finds them in the app: who tries the Builder goes through the same ones.</summary>
public interface IAgentRequestScreen
{
    /// <summary>Whether the app answers this person at all: the functions that are on and what their role may do.</summary>
    Task<bool> OpensForAsync(string userId, CancellationToken ct);

    /// <summary>What the app sends back, member by member, in the language of who reads.</summary>
    JsonElement Show(AgentRequestView view);
}
