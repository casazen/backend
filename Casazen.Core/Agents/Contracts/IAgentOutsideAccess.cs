namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// Whether the people of an organization may connect an assistant that is not CasaZen. What it reads leaves for another company, so an administrator decides for everybody and until
/// then the answer is no. It is asked again at every call: a token given before the change is still good for the sign-in service.
/// </summary>
public interface IAgentOutsideAccess
{
    Task<bool> IsAllowedAsync(Guid orgId, CancellationToken ct);

    Task<AgentOutsideChoice> GetAsync(Guid orgId, string userId, CancellationToken ct);

    Task<AgentOutsideChoice> SaveAsync(Guid orgId, string userId, bool allowed, CancellationToken ct);
}

/// <param name="CanManage">Who looks is an administrator and may change it.</param>
public sealed record AgentOutsideChoice(bool Allowed, bool CanManage);
