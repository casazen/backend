namespace Casazen.Core.Agents.Entities;

public class AgentEvaluationResult
{
    public const string NumberIndexName = "UIX_AgentEvaluationResults_EvaluationId_Number";
    public const int KeyMaxLength = 80;
    public const int CodeMaxLength = 80;
    public const int FamilyMaxLength = 80;
    public const int WhyMaxLength = 600;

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

    // How many times the AI was called, and what the conversation and the work after the yes cost.
    public int Calls { get; set; }
    public long BuildTokens { get; set; }
    public long RunTokens { get; set; }

    // From here on only the cases of the training have something: they are invented, so what was proposed can be kept and read.
    public string? Area { get; set; }
    public string? Family { get; set; }
    public string? Kind { get; set; }
    public string[] Skills { get; set; } = [];
    public bool IsUnseen { get; set; }
    public int Repetition { get; set; } = 1;
    public string? Cause { get; set; }
    public string? Why { get; set; }
    public string? Answer { get; set; }
    public string[] Cards { get; set; } = [];
    public string? Ready { get; set; }
    public string? ReadyUse { get; set; }
    public string[] Refusals { get; set; } = [];

    /// <summary>What the model wrote, call after call, in a case of the training that went wrong. Never of the exam.</summary>
    public string? Attempts { get; set; }
}
