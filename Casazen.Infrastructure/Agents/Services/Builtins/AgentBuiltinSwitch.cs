using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Builtins;

/// <summary>
/// The organizations that turned off a job CasaZen does for everybody. Only who turned it off has a row, and the row counts only with the engine on: without the page that
/// turns it on again the job works as it always did.
/// </summary>
public static class AgentBuiltinSwitch
{
    public static IQueryable<Guid>? OffIn(AppDbContext db, IFeatureFlags featureFlags, string key)
    {
        ArgumentNullException.ThrowIfNull(db);

        return featureFlags.IsOn(FeatureFlags.AgentEngine)
            ? db.AgentFlows.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(flow => flow.BuiltinKey == key && flow.DeletedAt == null && flow.Status == AgentFlowStatus.Paused).Select(flow => flow.OrgId)
            : null;
    }
}
