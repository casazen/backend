using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentSettingsService
{
    /// <summary>The rules of the organization, or the starting ones when nobody saved them yet.</summary>
    Task<AgentOrgSettings> GetAsync(Guid orgId, CancellationToken ct);

    Task<AgentSettingsView> ViewAsync(Guid orgId, CancellationToken ct);

    Task<AgentSettingsView> SaveAsync(Guid orgId, string userId, AgentSettingsChange change, CancellationToken ct);
}

public sealed record AgentSettingsChange(AgentAutonomy DefaultAutonomy, decimal DefaultMaxAmount, bool MemoryEnabled, bool ImprovementsEnabled, bool SuggestionsEnabled);

public sealed record AgentSettingsView(AgentOrgSettings Settings, AgentCreditView Credit, IReadOnlyList<AgentWebhookTarget> WebhookTargets);

public sealed record AgentCreditView(long Used, long Included, long Agents, long Updates);
