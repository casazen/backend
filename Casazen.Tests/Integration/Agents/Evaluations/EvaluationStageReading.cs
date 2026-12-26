using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Tests.Integration.Agents.Evaluations;

internal static class EvaluationStageReading
{
    public static async Task<int> CountFlowsAsync(this EvaluationStage stage, Guid orgId)
    {
        await using var scope = stage.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentFlows.IgnoreQueryFilters().CountAsync(flow => flow.OrgId == orgId);
    }

    public static bool GetRequiredFlag(this IServiceProvider services, string flag) => services.GetRequiredService<IFeatureFlags>().IsEnabled(flag);
}
