using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// «Affida un lavoro»: what a person writes in their own words becomes a flow, a change of one that is there, an action done now, the right page, or a clear no with the nearest
/// thing that can be done. The person can leave and come back: the conversation is kept until it expires.
/// </summary>
public interface IAgentRequestService
{
    Task<AgentRequestView> StartAsync(Guid orgId, string userId, AgentRequestInput input, CancellationToken ct);

    Task<AgentRequestView> GetAsync(Guid orgId, string userId, Guid id, CancellationToken ct);

    /// <summary><paramref name="answer"/> is the key of an option, a value, or a sentence.</summary>
    /// <param name="questionId">The question it answers, or <c>null</c> when none is open. When it is not the open one nothing is done.</param>
    Task<AgentRequestView> AnswerAsync(Guid orgId, string userId, Guid id, string answer, string? questionId, CancellationToken ct);

    /// <param name="questionId">As in <see cref="AnswerAsync"/>.</param>
    Task<AgentRequestView> AttachAsync(Guid orgId, string userId, Guid id, AgentRequestUpload file, string? questionId, CancellationToken ct);

    /// <summary>The first yes to a proposal tries it on the past cases; the one after the trial switches it on.</summary>
    Task<AgentRequestView> ConfirmAsync(Guid orgId, string userId, Guid id, AgentRequestChoice choice, AgentAutonomy? autonomy, CancellationToken ct);
}

public enum AgentRequestChoice
{
    Create,
    Modify,
    Separate,
    Cancel,
}

public sealed record AgentRequestInput(string Text, AgentRequestPlace Place);

public sealed record AgentRequestUpload(string FileName, byte[] Content);

public sealed record AgentRequestView(AgentRequest Request, AgentRequestState State);
