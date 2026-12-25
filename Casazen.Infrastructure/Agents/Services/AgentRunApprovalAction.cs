using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>A decision taken in the approval queue is the answer of the run: the action itself is done by the engine, with the limits the person said yes to.</summary>
public sealed class AgentRunApprovalAction(IAgentQuestions questions) : IApprovalOriginAction
{
    public string ItemType => ApprovalItemTypes.AgentAction;

    public string OriginAction => ApprovalOriginActions.ResumeAgentRun;

    public async Task<ApprovalActionResult> ExecuteAsync(ApprovalQueueItem item, string finalText, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        return await questions.AnswerAsync(item.OrgId, item.ItemId, userId, AgentAnswerOptions.Approve, null, ct) switch
        {
            AgentAnswerResult.Answered or AgentAnswerResult.AlreadyAnswered => ApprovalActionResult.Executed(),
            AgentAnswerResult.NotAllowed => ApprovalActionResult.Failed("agent_answer_not_allowed"),
            AgentAnswerResult.InvalidOption => ApprovalActionResult.Failed("agent_answer_needs_value"),
            _ => ApprovalActionResult.Failed("agent_wait_not_found"),
        };
    }

    public async Task OnRejectedAsync(ApprovalQueueItem item, string reason, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (reason == ApprovalQueueRules.ExpiredReason && userId == InternalActivity.ClosedBySystem)
            await questions.WakeAsync(item.OrgId, item.ItemId, AgentAnswerOptions.Expired, null, ct);
        else if (await questions.AnswerAsync(item.OrgId, item.ItemId, userId, AgentAnswerOptions.Reject, null, ct) == AgentAnswerResult.NotAllowed)
            throw new Casazen.Core.Exceptions.DomainForbiddenException("agent_answer_not_allowed", "AgentAnswerNotAllowed");
    }
}
