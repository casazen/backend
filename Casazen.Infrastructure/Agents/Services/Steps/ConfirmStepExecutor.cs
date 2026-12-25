using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Steps;

public sealed class ConfirmStepExecutor : IAgentStepExecutor
{
    private const int SummaryLength = 800;

    public AgentStepKind Kind => AgentStepKind.Confirm;

    public Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(context.Answer switch
        {
            { Option: AgentAnswerOptions.Approve } => AgentStepResult.Done(AgentReasons.ConfirmApproved),
            { Option: AgentAnswerOptions.Expired } => AgentStepResult.ToPerson(AgentReasons.ConfirmExpired),
            not null => new AgentStepResult(AgentStepProgress.Rejected, AgentStepOutcome.Rejected, AgentReasons.ConfirmRejected),
            null when context.DryRun => new AgentStepResult(AgentStepProgress.Completed, AgentStepOutcome.NeedsConfirmation, AgentReasons.ConfirmSimulated),
            null => AgentStepResult.Suspend(
                new AgentWaitRequest(AgentWaitKind.Confirmation, AgentReasons.ConfirmStep)
                {
                    Question = new AgentQuestion(
                        AgentReasons.ConfirmStep,
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["flow"] = context.FlowName },
                        [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true), new AgentQuestionOption(AgentAnswerOptions.Reject)])
                    {
                        Title = context.Step.Message,
                        Detail = SummaryOf(context),
                    },
                },
                AgentStepOutcome.NeedsConfirmation),
        });
    }

    /// <summary>What the steps named in the input say of their work, so the person knows what the question is about.</summary>
    private static string? SummaryOf(AgentStepContext context)
    {
        var parts = context.Step.Input
            .Select(key => context.Outputs.TryGetValue(key, out var output) && output.ValueKind == JsonValueKind.Object
                           && output.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String ? summary.GetString()!.Trim() : string.Empty)
            .Where(text => text.Length > 0)
            .Select(text => text.Length <= SummaryLength ? text : text[..SummaryLength]);
        return string.Join('\n', parts) is { Length: > 0 } detail ? detail : null;
    }
}
