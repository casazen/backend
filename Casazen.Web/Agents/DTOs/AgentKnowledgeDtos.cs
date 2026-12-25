namespace Casazen.Web.Agents.DTOs;

/// <summary><c>Kind</c> is <c>Function</c>, <c>Specialist</c>, <c>Automation</c> or <c>Guide</c>.</summary>
public sealed record AgentKnowledgeArticleDto(string Key, string Kind, string Title, string Text);
