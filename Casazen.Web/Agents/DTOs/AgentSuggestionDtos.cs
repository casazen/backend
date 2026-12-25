namespace Casazen.Web.Agents.DTOs;

public sealed record AgentSuggestionDto(
    Guid Id, string Signature, string Title, string Detail, int Count, int WindowDays, string Kind, string When, string What, string Status);

public sealed record DismissAgentSuggestionDto(bool Forever);
