using Casazen.Core.Agents;
using Casazen.Core.Exceptions;

namespace Casazen.Infrastructure.Agents.Services;

internal static class AgentErrors
{
    public static NotFoundException FlowNotFound() => new("The flow was not found or is not within reach") { Code = "agent_flow_not_found", MessageKey = "AgentFlowNotFound" };

    public static NotFoundException RunNotFound() => new("The run was not found or is not within reach") { Code = "agent_run_not_found", MessageKey = "AgentRunNotFound" };

    public static DomainForbiddenException NoAccess() => new("agent_no_access", "AgentNoAccess");

    public static DomainForbiddenException SettingsForAdministrators() => new("agent_settings_administrators_only", "AgentSettingsAdministratorsOnly");

    public static DomainForbiddenException NotYours() => new("agent_flow_not_yours", "AgentFlowNotYours");

    public static DomainRuleException Invalid(IReadOnlyList<AgentFlowProblem> problems) => new("agent_flow_definition_invalid", "AgentFlowDefinitionInvalid")
    {
        Extensions = new Dictionary<string, object?> { ["errors"] = problems.Select(problem => new { path = problem.Path, code = problem.Code }).ToList() },
    };

    public static NotFoundException MemoryNotFound() => new("The memory was not found or is not within reach") { Code = "agent_memory_not_found", MessageKey = "AgentMemoryNotFound" };

    public static NotFoundException MemorySubjectNotFound() =>
        new("The subject of the memory was not found or is not within reach") { Code = "agent_memory_subject_not_found", MessageKey = "AgentMemorySubjectNotFound" };

    public static DomainRuleException MemoryOff() => new("agent_memory_off", "AgentMemoryOff");

    public static DomainRuleException MemoryInSettings(string url) => new("agent_memory_in_settings", "AgentMemoryInSettings")
    {
        Extensions = new Dictionary<string, object?> { ["settingsUrl"] = url },
    };

    public static NotFoundException SuggestionNotFound() => new("The suggestion was not found") { Code = "agent_suggestion_not_found", MessageKey = "AgentSuggestionNotFound" };

    public static NotFoundException ImprovementNotFound() => new("The improvement was not found or is not within reach") { Code = "agent_improvement_not_found", MessageKey = "AgentImprovementNotFound" };

    public static DomainConflictException ImprovementStale() => new("agent_improvement_stale", "AgentImprovementStale");
}
