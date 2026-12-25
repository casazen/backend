using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>A flow as it is in use, with everything a trial of it needs.</summary>
public sealed record AgentFlowInUse(AgentFlow Flow, AgentFlowVersion Version, AgentFlowDefinition Definition, IReadOnlyList<AgentScriptDraft> Scripts);

public sealed class AgentFlowsInUse(AppDbContext db, IAgentToolCatalog catalog)
{
    /// <returns><c>null</c> when nothing may be changed: the flow is off, contains only a routine, or waits for the update of the functions it uses.</returns>
    public async Task<AgentFlowInUse?> FindAsync(Guid orgId, Guid flowId, CancellationToken ct)
    {
        var flow = await db.AgentFlows.AsNoTracking()
            .FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == flowId && row.DeletedAt == null && row.Status == AgentFlowStatus.Active && row.RoutineId == null, ct);
        var version = flow is null ? null : await db.AgentFlowVersions.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == orgId && row.FlowId == flow.Id && row.Number == flow.ActiveVersion, ct);
        if (flow is null || version is null || AgentFlowDefinition.FromStored(version.DefinitionJson) is not { } definition)
            return null;

        // A new version takes the functions of today: with older ones the difference would not be only the one the person reads.
        var pins = await AgentFunctionPins.OfAsync(db, orgId, version.Id, ct);
        if (pins.Any(function => catalog.Find(function.Key)?.Descriptor.Version != function.Value))
            return null;

        var scripts = await db.AgentScripts.AsNoTracking()
            .Where(script => script.OrgId == orgId && script.FlowVersionId == version.Id)
            .Select(script => new AgentScriptDraft(script.StepKey, script.Code, script.Explanation, script.AllowedFunctions))
            .ToListAsync(ct);
        return new AgentFlowInUse(flow, version, definition, scripts);
    }

    /// <summary>Who the organization works with, by identifier.</summary>
    public async Task<IReadOnlyDictionary<Guid, string>> SuppliersAsync(Guid orgId, CancellationToken ct) =>
        await db.TrustedSuppliers.AsNoTracking()
            .Where(trusted => trusted.OrgId == orgId && trusted.RemovedAt == null)
            .Join(db.SupplierProfiles.AsNoTracking(), trusted => trusted.SupplierOrgId, profile => profile.OrgId, (_, profile) => new { profile.OrgId, profile.LegalName })
            .Distinct()
            .ToDictionaryAsync(supplier => supplier.OrgId, supplier => supplier.LegalName, ct);
}
