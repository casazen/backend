using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

public static class AgentToolInput
{
    /// <summary>What a yes is tied to: this tool, in this version, with this input. An executor that suspends on a confirmation puts it in its wait.</summary>
    public static string Fingerprint(AgentToolDescriptor tool, JsonElement input)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return AgentJson.Fingerprint($"{tool.Name}@{tool.Version}", input);
    }

    /// <summary>The wait for the yes to a write the runner did not let through.</summary>
    public static AgentWaitRequest ConfirmationWait(AgentToolDescriptor tool, JsonElement input, AgentToolResult result)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(result);

        var request = result.Confirmation ?? new AgentConfirmationRequest(result.ReasonCode, null, null, new Dictionary<string, string>(), null);
        return new AgentWaitRequest(Enums.AgentWaitKind.Confirmation, request.Code)
        {
            Tool = tool.Name,
            InputHash = Fingerprint(tool, input),
            Deadline = request.Deadline,
            Question = new AgentQuestion(
                request.Code,
                request.Facts,
                [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true), new AgentQuestionOption(AgentAnswerOptions.Reject)])
            {
                Amount = request.Amount,
                Currency = request.Currency,
                Input = request is { Code: AgentReasons.ToolAmountOverLimit, Amount: { } amount }
                    ? new AgentQuestionInput(AgentQuestionInput.AmountKind, AgentJson.ToElement(amount))
                    : request.Input,
            },
        };
    }
}
