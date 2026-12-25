using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>A version of a flow keeps using the functions as they were when it was written, until an update brings it to the new ones.</summary>
internal static class AgentFunctionPins
{
    public static async Task<IReadOnlyDictionary<string, int>> OfAsync(AppDbContext db, Guid orgId, Guid flowVersionId, CancellationToken ct)
    {
        var used = await db.AgentFlowDependencies.AsNoTracking()
            .Where(dependency => dependency.OrgId == orgId && dependency.FlowVersionId == flowVersionId)
            .Select(dependency => new { dependency.FunctionName, dependency.FunctionVersion })
            .ToListAsync(ct);
        return used.GroupBy(function => function.FunctionName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(function => function.FunctionVersion), StringComparer.Ordinal);
    }
}
