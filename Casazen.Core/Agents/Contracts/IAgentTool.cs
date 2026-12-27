using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentTool
{
    AgentToolDescriptor Descriptor { get; }

    Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct);
}

public sealed record AgentToolDescriptor(string Name, int Version, AgentToolEffect Effect, string Permission, string? FeatureFlag, string InputSchema, AgentConfirmation Confirmation, string Description)
{
    /// <summary>Called with only some of its values it says which ones are missing, in the order to ask them: nobody has to collect them before.</summary>
    public bool AsksForData { get; init; }

    /// <summary>The members of what it returns, for who writes a script that reads them. A member that may be missing ends with a question mark.</summary>
    public string? Gives { get; init; }

    /// <summary>The write this read is only the first half of, with the same values.</summary>
    public AgentToolPreparation? Prepares { get; init; }
}

/// <param name="Tool">The function that writes.</param>
/// <param name="When">The reason code of the read that found something to write.</param>
/// <param name="Carries">The member of the answer of the read the write wants in its input.</param>
public sealed record AgentToolPreparation(string Tool, string When, string? Carries = null);

public sealed record AgentToolCall(Guid OrgId, string UserId, Guid? RunId, string IdempotencyKey, JsonElement Input, bool DryRun)
{
    /// <summary>A person asked for this one thing, now and outside of a flow: its preview looks at the case as it is today, unlike the trial of a flow.</summary>
    public bool AskedNow { get; init; }

    /// <summary>The case is about a job of a supplier that is there: the trial of a flow looks at it as the supplier left it, and not at the stay before anybody was asked.</summary>
    public bool OfAJob { get; init; }

    /// <summary><see cref="AgentSubject.LateAt"/> of the case.</summary>
    public DateTime? LateAt { get; init; }

    /// <summary><see cref="AgentSubject.OnlyObserved"/> of the case.</summary>
    public bool OnlyObserved { get; init; }

    public AgentToolCall About(AgentSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return this with { OfAJob = subject.Job() is not null, LateAt = subject.LateAt, OnlyObserved = subject.OnlyObserved };
    }
}

public sealed record AgentToolResult(AgentStepOutcome Outcome, string ReasonCode, JsonElement? Output = null, AgentConfirmationRequest? Confirmation = null, IReadOnlyList<AgentEvidence>? Evidence = null)
{
    public AgentToolNeed? Need { get; init; }
}

public sealed record AgentConfirmationRequest(string Code, decimal? Amount, string? Currency, IReadOnlyDictionary<string, string> Facts, DateTime? Deadline)
{
    /// <summary>What the person looks at before answering, when a sentence is not enough. It carries no answer back.</summary>
    public AgentQuestionInput? Input { get; init; }
}

public sealed record AgentEvidence(string Kind, string Reference)
{
    /// <summary>On a refusal: the page where the person sets right what stopped it. Nobody else can.</summary>
    public const string SetRightAt = "setRightAt";
}
