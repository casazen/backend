namespace Casazen.Web.Agents.DTOs;

/// <summary>
/// <c>source</c> is <c>operator</c> for what a person said, or the sentence that says how CasaZen noticed it. <c>expiresAt</c> is only the date a person chose; <c>recheckAt</c> is
/// when CasaZen asks whether it is still true. For a habit a person confirmed, <c>createdAt</c> is when they confirmed it.
/// </summary>
public sealed record AgentMemoryDto(
    Guid Id,
    string Scope,
    AgentMemorySubjectDto? Subject,
    string Text,
    string Source,
    string Status,
    DateTime CreatedAt,
    DateTime? ExpiresAt,
    IReadOnlyList<Guid> ConflictsWith,
    string? AuthorName,
    bool ByReader,
    DateTime? RecheckAt,
    AgentMemorySettingDto? Setting,
    DateTime? LastUsedAt);

public sealed record AgentMemorySubjectDto(string Type, Guid Id, string Label);

public sealed record AgentMemorySettingDto(string Code, string? Current, string Url);

public sealed record CreateAgentMemoryDto(string? Scope, string? SubjectType, Guid? SubjectId, string? Text, DateTime? ExpiresAt);

public sealed class ChangeAgentMemoryDto
{
    private DateTime? _expiresAt;

    public string? Text { get; init; }

    /// <summary>Left out it stays as it is; <c>null</c> takes the date away.</summary>
    public DateTime? ExpiresAt
    {
        get => _expiresAt;
        init
        {
            _expiresAt = value;
            HasExpiresAt = true;
        }
    }

    internal bool HasExpiresAt { get; private init; }
}
