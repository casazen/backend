namespace Casazen.Core.Agents.Entities;

public class AgentEvaluationResult
{
    public const string NumberIndexName = "UIX_AgentEvaluationResults_EvaluationId_Number";
    public const int KeyMaxLength = 80;
    public const int CodeMaxLength = 80;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EvaluationId { get; set; }
    public int Number { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Specialist { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public string Expected { get; set; } = string.Empty;
    public string Actual { get; set; } = string.Empty;
    public string[] Tools { get; set; } = [];
    public int Questions { get; set; }
    public long Tokens { get; set; }
    public int DurationMs { get; set; }
    public string? ErrorCode { get; set; }
}
