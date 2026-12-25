namespace Casazen.Web.Agents.DTOs;

/// <summary>
/// <c>Before</c> is the version in use with how it did on the cases of the trial, <c>After</c> the same for the new one. <c>CanDecide</c> says whether who looks may answer:
/// the others only read.
/// </summary>
public sealed record AgentImprovementDto(
    Guid Id,
    Guid FlowId,
    string FlowName,
    string Title,
    string Text,
    AgentImprovementScoreDto Before,
    AgentImprovementScoreDto After,
    IReadOnlyList<AgentImprovementChangeDto> Changes,
    IReadOnlyList<AgentImprovementCaseDto> Cases,
    bool CanDecide,
    DateTime CreatedAt,
    AgentImprovementSavingDto? Saving = null);

/// <summary>The AI tokens of a case, on average, with the version in use and with the new one, and the cases out of all that the code would have done by itself.</summary>
public sealed record AgentImprovementSavingDto(int Before, int After, int Recognized, int Cases);

public sealed record AgentImprovementScoreDto(int Version, int Right, int Total);

public sealed record AgentImprovementChangeDto(string Title, string Before, string After);

/// <summary>How the same case ends with the version in use and with the new one, and whether each end is right.</summary>
public sealed record AgentImprovementCaseDto(string Label, AgentImprovementEndDto Before, AgentImprovementEndDto After);

public sealed record AgentImprovementEndDto(bool Right, string Text);

public sealed record AgentImprovementAcceptedDto(int Version);
