using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Outside;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// A decision taken in the approval queue is the answer of the run: the action itself is done by the engine, with the limits the person said yes to. The requests of the connected
/// assistants have no run: the yes does what they ask.
/// </summary>
public sealed class AgentRunApprovalAction(IAgentQuestions questions, AgentOutsideRequests outside) : IApprovalOriginAction
{
    public string ItemType => ApprovalItemTypes.AgentAction;

    public string OriginAction => ApprovalOriginActions.ResumeAgentRun;

    public async Task<ApprovalActionResult> ExecuteAsync(ApprovalQueueItem item, string finalText, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (await outside.AcceptAsync(item, userId, ct) is { } done)
            return done;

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
        var expired = reason == ApprovalQueueRules.ExpiredReason && userId == InternalActivity.ClosedBySystem;
        if (await outside.RefuseAsync(item, expired, ct))
            return;

        if (expired)
            await questions.WakeAsync(item.OrgId, item.ItemId, AgentAnswerOptions.Expired, null, ct);
        else if (await questions.AnswerAsync(item.OrgId, item.ItemId, userId, AgentAnswerOptions.Reject, null, ct) == AgentAnswerResult.NotAllowed)
            throw new Casazen.Core.Exceptions.DomainForbiddenException("agent_answer_not_allowed", "AgentAnswerNotAllowed");
    }
}
