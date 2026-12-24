using Casazen.Core.Routines.Models;

namespace Casazen.Core.Routines.Contracts;

public interface IRoutineProposalService
{
    /// <summary>What the conversation with the host becomes; nothing is saved. <c>null</c> when no AI provider answers.</summary>
    Task<RoutineProposal?> ProposeAsync(Guid orgId, IReadOnlyList<RoutineConversationTurn> turns, CancellationToken cancellationToken = default);
}
