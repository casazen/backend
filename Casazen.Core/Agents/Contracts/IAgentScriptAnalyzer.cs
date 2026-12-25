namespace Casazen.Core.Agents.Contracts;

public interface IAgentScriptAnalyzer
{
    AgentScriptAnalysis Analyze(string code, IReadOnlyList<string> allowedFunctions);
}

public sealed record AgentScriptAnalysis(bool Ok, IReadOnlyList<string> UsedFunctions, IReadOnlyList<string> Problems);
