namespace Casazen.Core.Agents.Contracts;

/// <summary>What a person opened with their own identity closes when they leave the organization. What belongs to the organization, like the password of a site, stays.</summary>
public interface IPortalHolderExit
{
    /// <summary>Works in the transaction of the caller, which saves it with its own change.</summary>
    Task<int> WithdrawAsync(Guid orgId, string userId, CancellationToken ct);
}
