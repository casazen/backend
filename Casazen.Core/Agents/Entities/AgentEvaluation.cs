using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Entities;

/// <summary>A round of invented cases played by the real AI, inside a workspace made for it and deleted at the end.</summary>
public class AgentEvaluation
{
    public const string ActiveIndexName = "UIX_AgentEvaluations_Active";
    public const string StartCodeIndexName = "UIX_AgentEvaluations_StartCode";
    public const string SchemaPrefix = "agent_eval_";
    public const int CodeMaxLength = 80;
    public const int StartCodeMaxLength = 80;
    public const int UserIdMaxLength = 255;
    public const int NameMaxLength = 120;

    public Guid Id { get; set; } = Guid.NewGuid();
    public AgentEvaluationSet Set { get; set; }

    // Which cases of the set, as they were asked for. Only a round of the training has it.
    public string? Selection { get; set; }

    // The functions of the agents that were on while it was played.
    public string[] Flags { get; set; } = [];

    public AgentEvaluationStatus Status { get; set; }
    public string? ReasonCode { get; set; }

    // The code of the configuration that asked for this round: it starts one round, whatever the restarts and the instances.
    public string? StartCode { get; set; }

    public string? RequestedByUserId { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }

    // The process that plays the round says it is alive here: when it stops saying it, somebody else closes the round and deletes its data.
    public DateTime LastSeenAt { get; set; }

    public DateTime? StopRequestedAt { get; set; }
    public int Cases { get; set; }
    public int Right { get; set; }
    public int Wrong { get; set; }
    public int Errors { get; set; }
    public int OutOfLimits { get; set; }
    public int Invented { get; set; }
    public int Duplicates { get; set; }
    public long Tokens { get; set; }
    public long TokenLimit { get; set; }
    public int? MedianMs { get; set; }

    // The round works in a schema of its own, beside the one of the application: no job of the application ever sees its bookings and its guests. Known from the id, so whoever
    // finds a round that was cut off knows what to delete.
    public string Schema => $"{SchemaPrefix}{Id:N}";

    public bool IsActive => Status is AgentEvaluationStatus.Queued or AgentEvaluationStatus.Running;
}
