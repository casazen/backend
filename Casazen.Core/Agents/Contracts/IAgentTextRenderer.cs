using System.Globalization;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The words of the codes of the engine, in the language of who reads. No culture means the one of the request, or Italian in a job.</summary>
public interface IAgentTextRenderer
{
    AgentQuestionText Question(AgentQuestion question, CultureInfo? culture = null);

    /// <summary>The name of a function for a person.</summary>
    string Tool(string name);

    /// <summary>When a flow starts, for a person.</summary>
    string Trigger(AgentFlowTrigger? trigger);

    /// <summary>Why a function refused, for a person. Nothing when its code has no words of its own.</summary>
    string? Refusal(string code);
}

public sealed record AgentQuestionText(string Title, string? Detail, IReadOnlyDictionary<string, string> Options);
