using Casazen.Core.Agents.Contracts;
using Casazen.Core.Multitenancy;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>Looks for a habit a few seconds after an action. A failure is not tried again: the next action, or the night, looks at the same counts.</summary>
public sealed class AutomationSuggestionJob(IServiceScopeFactory scopes)
{
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task RecognizeAsync(Guid orgId, string userId, string actionCode, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        await scope.ServiceProvider.GetRequiredService<IAutomationSuggestions>().RecognizeAsync(orgId, userId, actionCode, ct);
    }
}
