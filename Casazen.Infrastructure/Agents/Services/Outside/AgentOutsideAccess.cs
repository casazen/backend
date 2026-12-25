using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.OrgTeam;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Outside;

public sealed class AgentOutsideAccess(AppDbContext db, IAgentReachReader reaches, IActivityLog activityLog, TimeProvider clock) : IAgentOutsideAccess
{
    /// <summary>What the activity log says was changed. The choice itself is told: who let the data of the guests out has to be found again.</summary>
    public const string SwitchedOn = "outsideAssistantsOn";
    public const string SwitchedOff = "outsideAssistantsOff";

    public Task<bool> IsAllowedAsync(Guid orgId, CancellationToken ct) => db.AgentOrgSettings.AsNoTracking().AnyAsync(settings => settings.OrgId == orgId && settings.OutsideAssistantsAllowed, ct);

    public async Task<AgentOutsideChoice> GetAsync(Guid orgId, string userId, CancellationToken ct) =>
        new(await IsAllowedAsync(orgId, ct), await IsAdministratorAsync(orgId, userId, ct));

    public async Task<AgentOutsideChoice> SaveAsync(Guid orgId, string userId, bool allowed, CancellationToken ct)
    {
        if (!await IsAdministratorAsync(orgId, userId, ct))
            throw AgentErrors.SettingsForAdministrators();

        // The same lock as the other rules: they are kept in one row, which may not be there yet.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentFlows, orgId.ToString("N")));
        if (await IsAllowedAsync(orgId, ct) != allowed)
        {
            var settings = await AgentOrgSettingsRow.ForChangeAsync(db, orgId, userId, clock.GetUtcNow().UtcDateTime, ct);
            settings.OutsideAssistantsAllowed = allowed;
            activityLog.Record(OrgActivity.Of(orgId, OrgActivityType.OrgSettingsChanged, userId, orgId.ToString(), (OrgActivityDetailKeys.Part, allowed ? SwitchedOn : SwitchedOff)));
            await db.SaveChangesAsync(ct);
        }

        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return new AgentOutsideChoice(allowed, CanManage: true);
    }

    private async Task<bool> IsAdministratorAsync(Guid orgId, string userId, CancellationToken ct) => await reaches.ReachAsync(orgId, userId, ct) is { IsAdministrator: true };
}
