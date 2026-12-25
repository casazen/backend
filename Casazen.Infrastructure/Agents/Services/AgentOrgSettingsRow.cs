using Casazen.Core.Agents.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>The rules of an organization, to change them: the row is written the first time somebody saves something.</summary>
internal static class AgentOrgSettingsRow
{
    public static async Task<AgentOrgSettings> ForChangeAsync(AppDbContext db, Guid orgId, string userId, DateTime now, CancellationToken ct)
    {
        var settings = await db.AgentOrgSettings.FirstOrDefaultAsync(s => s.OrgId == orgId, ct);
        if (settings is null)
            db.AgentOrgSettings.Add(settings = new AgentOrgSettings { OrgId = orgId, CreatedAt = now });

        (settings.UpdatedByUserId, settings.UpdatedAt) = (userId, now);
        return settings;
    }
}
