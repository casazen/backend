namespace Casazen.Web.Agents.DTOs;

public sealed record AgentTemplateDto(string Key, string Name, string Description, IReadOnlyList<string> Kinds, bool UsesAi);
