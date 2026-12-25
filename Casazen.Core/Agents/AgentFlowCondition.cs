using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents;

/// <summary>
/// The <c>when</c> of a step: the code of a control or <c>deadline.at_risk</c>, or <c>step.&lt;key&gt;.&lt;ok|rejected|failed|skipped&gt;</c> for how another step ended.
/// <c>not:</c> in front turns it round.
/// </summary>
public sealed record AgentFlowCondition(string Code, bool Negated, string? StepKey, AgentStepOutcome? StepOutcome)
{
    private const string Not = "not:";
    private const string Step = "step.";

    public static AgentFlowCondition Parse(string when)
    {
        ArgumentNullException.ThrowIfNull(when);

        var negated = when.StartsWith(Not, StringComparison.Ordinal);
        var code = negated ? when[Not.Length..] : when;
        if (!code.StartsWith(Step, StringComparison.Ordinal) || code.LastIndexOf('.') is var last && last <= Step.Length)
            return new AgentFlowCondition(code, negated, null, null);

        return new AgentFlowCondition(code, negated, code[Step.Length..last], code[(last + 1)..] switch
        {
            "ok" => AgentStepOutcome.Ok,
            "rejected" => AgentStepOutcome.Rejected,
            "failed" => AgentStepOutcome.Failed,
            "skipped" => AgentStepOutcome.Skipped,
            _ => null,
        });
    }
}
