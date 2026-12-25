namespace Casazen.Web.Agents.DTOs;

public sealed record AddAgentWebhookTargetDto(string? Host, bool? IncludesGuests);

public sealed record ConfirmAgentWebhookTargetDto(bool? IncludesGuests);

public sealed record AgentWebhookSecretDto(string Secret);

public sealed record AgentWebhookAddressDto(string Url, bool HasKey, DateTime? LastArrivalAt);

public sealed record AgentWebhookKeyDto(string Url, string Key);
