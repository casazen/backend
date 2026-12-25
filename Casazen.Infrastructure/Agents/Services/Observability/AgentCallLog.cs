using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Observability;

public sealed class AgentCallLog(IServiceScopeFactory scopes, IFeatureFlags featureFlags, TimeProvider clock, ILogger<AgentCallLog> logger) : IAgentCallLog
{
    // The step waits for this row: a database in trouble must not hold it longer than this.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    public async Task RecordAsync(AgentCallRecord call)
    {
        ArgumentNullException.ThrowIfNull(call);

        AgentMetrics.Called(call);
        if (!featureFlags.IsEnabled(FeatureFlags.AgentObservability))
            return;

        try
        {
            using var limit = new CancellationTokenSource(Patience);

            // A context of its own: the row stays even when the work around it is rolled back, which is when it matters most.
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(call.OrgId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AgentCalls.Add(new AgentCall
            {
                OrgId = call.OrgId,
                RunId = call.RunId,
                Kind = call.Kind,
                Tool = Cut(call.Tool, AgentCall.NameMaxLength),
                Provider = Cut(call.Provider, AgentCall.NameMaxLength),
                Model = Cut(call.Model, AgentCall.NameMaxLength),
                Outcome = call.Outcome,
                ReasonCode = Cut(call.ReasonCode, AgentCall.CodeMaxLength),
                Tokens = (int)Math.Clamp(call.Tokens, 0, int.MaxValue),
                DurationMs = (int)Math.Clamp(call.Duration.TotalMilliseconds, 0, int.MaxValue),
                At = clock.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync(limit.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning("The {Kind} call of run {RunId} in org {OrgId} was not written: {ErrorType}", call.Kind, call.RunId, call.OrgId, ex.GetType().Name);
        }
    }

    private static string? Cut(string? text, int length) => text is null || text.Length <= length ? text : text[..length];
}
