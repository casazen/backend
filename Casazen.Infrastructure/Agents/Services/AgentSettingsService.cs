using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentSettingsService(AppDbContext db, IAgentReachReader reaches, IOrgAiCredit credit, TimeProvider clock) : IAgentSettingsService
{
    public async Task<AgentOrgSettings> GetAsync(Guid orgId, CancellationToken ct) =>
        await db.AgentOrgSettings.AsNoTracking().FirstOrDefaultAsync(s => s.OrgId == orgId, ct) ?? new AgentOrgSettings { OrgId = orgId };

    public async Task<AgentSettingsView> ViewAsync(Guid orgId, CancellationToken ct)
    {
        var settings = await GetAsync(orgId, ct);
        var month = await credit.GetAsync(orgId, ct);
        var usage = await AgentTokenLedger.OfMonthAsync(db, orgId, credit.CurrentPeriod(), ct);
        var targets = await db.AgentWebhookTargets.AsNoTracking()
            .Where(target => target.OrgId == orgId && target.RevokedAt == null)
            .OrderBy(target => target.Host).ThenBy(target => target.Id)
            .ToListAsync(ct);
        return new AgentSettingsView(
            settings,
            new AgentCreditView(month.UsedTokens, month.IncludedTokens + month.TopUpTokens, usage.GetValueOrDefault(AgentTokenPurposes.Agents), usage.GetValueOrDefault(AgentTokenPurposes.Updates)),
            targets);
    }

    public async Task<AgentSettingsView> SaveAsync(Guid orgId, string userId, AgentSettingsChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        if (await reaches.ReachAsync(orgId, userId, ct) is not { IsAdministrator: true })
            throw new DomainForbiddenException("agent_settings_administrators_only", "AgentSettingsAdministratorsOnly");
        if (change.DefaultMaxAmount is < 0 or > AgentOrgSettings.HighestMaxAmount)
            throw new DomainRuleException("agent_amount_invalid", "AgentAmountInvalid");

        var now = clock.GetUtcNow().UtcDateTime;
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentFlows, orgId.ToString("N")));
        var settings = await db.AgentOrgSettings.FirstOrDefaultAsync(s => s.OrgId == orgId, ct);
        if (settings is null)
            db.AgentOrgSettings.Add(settings = new AgentOrgSettings { OrgId = orgId, CreatedAt = now });

        settings.DefaultAutonomy = change.DefaultAutonomy;
        settings.DefaultMaxAmount = change.DefaultMaxAmount;
        settings.MemoryEnabled = change.MemoryEnabled;
        settings.ImprovementsEnabled = change.ImprovementsEnabled;
        settings.SuggestionsEnabled = change.SuggestionsEnabled;
        settings.UpdatedByUserId = userId;
        settings.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return await ViewAsync(orgId, ct);
    }
}
