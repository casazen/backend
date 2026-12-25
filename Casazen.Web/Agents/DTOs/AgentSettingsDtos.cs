namespace Casazen.Web.Agents.DTOs;

public sealed record AgentSettingsDto(
    string DefaultAutonomy,
    decimal DefaultMaxAmount,
    bool MemoryEnabled,
    bool ImprovementsEnabled,
    bool SuggestionsEnabled,
    AgentCreditDto Credit,
    IReadOnlyList<AgentWebhookTargetDto> WebhookTargets);

public sealed record AgentCreditDto(long Used, long Included, long Agents, long Updates);

public sealed record AgentWebhookTargetDto(Guid Id, string Host, DateTime? ConfirmedAt, bool IncludesGuests = false, DateTime? GuestsConfirmedAt = null);

public sealed record SaveAgentSettingsDto(string? DefaultAutonomy, decimal? DefaultMaxAmount, bool? MemoryEnabled, bool? ImprovementsEnabled, bool? SuggestionsEnabled);
