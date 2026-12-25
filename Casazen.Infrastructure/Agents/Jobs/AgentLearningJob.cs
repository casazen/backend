using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Memory;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>Every night: what the guests ask, the habits of suppliers and houses, the repeated actions no event looked at. Queries only, no AI.</summary>
[DisableConcurrentExecution(timeoutInSeconds: 60)]
public sealed class AgentLearningJob(
    AppDbContext db, IServiceScopeFactory scopes, IFeatureFlags featureFlags, IConfiguration configuration, IOptions<AutomationSuggestionOptions> options, TimeProvider clock, ILogger<AgentLearningJob> logger)
{
    public const string RecurringJobId = "agent-learning";
    public const string Cron = "40 2 * * *";

    public async Task ExecuteAsync(CancellationToken ct)
    {
        var memory = featureFlags.IsOn(FeatureFlags.AgentMemory);
        var suggestions = featureFlags.IsOn(FeatureFlags.AutomationSuggestions);
        if (!memory && !suggestions)
            return;

        foreach (var orgId in await db.Orgs.AsNoTracking().OrderBy(org => org.Id).Select(org => org.Id).ToListAsync(ct))
        {
            if (!await CommercialModuleAccess.HasAsync(db, orgId, CommercialAddon.Ai, configuration, ct))
                continue;

            if (memory)
            {
                await ForOrgAsync(orgId, "guest requests", ct, (services, on) => on ? services.GetRequiredService<GuestRequestCounter>().CountAsync(orgId, ct) : Task.CompletedTask);
                await ForOrgAsync(orgId, "habits", ct, (services, on) => on ? services.GetRequiredService<AgentHabitObserver>().ObserveAsync(orgId, ct) : Task.CompletedTask);
            }

            if (suggestions)
                await SuggestAsync(orgId, ct);
        }
    }

    private async Task SuggestAsync(Guid orgId, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-options.Value.WindowDays);
        var people = await db.OperatorActions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(action => action.OrgId == orgId && action.OccurredAt >= since)
            .Select(action => action.UserId).Distinct()
            .ToListAsync(ct);
        foreach (var userId in people)
            await ForOrgAsync(orgId, "suggestions", ct, (services, _) => services.GetRequiredService<IAutomationSuggestions>().RecognizeAsync(orgId, userId, justDone: null, ct));
    }

    // One organization that goes wrong does not hold the others.
    private async Task ForOrgAsync(Guid orgId, string part, CancellationToken ct, Func<IServiceProvider, bool, Task> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        try
        {
            await work(scope.ServiceProvider, (await scope.ServiceProvider.GetRequiredService<IAgentSettingsService>().GetAsync(orgId, ct)).MemoryEnabled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The nightly learning ({Part}) failed for org {OrgId}", part, orgId);
        }
    }
}
