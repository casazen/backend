namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// A job CasaZen does by itself in one step of a flow, action after action. It follows the rules of <see cref="IAgentStepExecutor"/>, and whatever it writes goes through the tools: their
/// permissions, their questions and their keys are the same for everybody.
/// </summary>
public interface IAgentBuiltinWork
{
    /// <summary>What goes in the <c>target</c> of the step.</summary>
    string Target { get; }

    /// <summary>What it does, for the AI that writes a flow.</summary>
    string Meaning { get; }

    /// <summary>The functions it writes with. A step of a flow names only the job, so this is what its writes are checked against afterwards.</summary>
    IReadOnlyList<string> Tools { get; }

    Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct);
}
