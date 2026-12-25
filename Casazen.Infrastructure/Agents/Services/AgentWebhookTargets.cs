using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentWebhookTargets(
    AppDbContext db, IAgentReachReader reaches, IOptions<SafeExternalHttpOptions> http, TimeProvider clock, ILogger<AgentWebhookTargets> logger) : IAgentWebhookTargets
{
    public const int MaxTargets = 30;

    public async Task<IReadOnlyList<AgentWebhookTarget>> ListAsync(Guid orgId, CancellationToken ct) =>
        await db.AgentWebhookTargets.AsNoTracking()
            .Where(target => target.OrgId == orgId && target.RevokedAt == null)
            .OrderBy(target => target.Host).ThenBy(target => target.Id)
            .ToListAsync(ct);

    public async Task<AgentWebhookTarget> AddAsync(Guid orgId, string userId, string? address, bool includesGuests, CancellationToken ct)
    {
        await AdministratorOrThrowAsync(orgId, userId, ct);
        var url = UrlOf(address);
        var target = new AgentWebhookTarget
        {
            OrgId = orgId,
            Key = AgentWebhookTargetKeys.Of(url.IdnHost),
            Host = url.IdnHost.TrimEnd('.').ToLowerInvariant(),
            Url = url.AbsoluteUri,
            Secret = WebhookSignature.NewSecret(),
            CreatedByUserId = userId,
            IncludesGuests = includesGuests,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };

        await InLockAsync(orgId, async () =>
        {
            var known = await db.AgentWebhookTargets.Where(row => row.OrgId == orgId && row.RevokedAt == null).Select(row => row.Key).ToListAsync(ct);
            if (known.Contains(target.Key))
                throw new DomainConflictException("agent_webhook_target_known", "AgentWebhookTargetKnown");
            if (known.Count >= MaxTargets)
                throw new DomainConflictException("agent_webhook_targets_too_many", "AgentWebhookTargetsTooMany", MaxTargets);

            db.AgentWebhookTargets.Add(target);
        }, ct);
        logger.LogInformation("Agent webhook target {TargetId} ({Host}) added to org {OrgId}, to be confirmed", target.Id, target.Host, orgId);
        return target;
    }

    public async Task<AgentWebhookTarget> ConfirmAsync(Guid orgId, string userId, Guid targetId, bool includesGuests, CancellationToken ct)
    {
        var target = await ChangeAsync(orgId, userId, targetId, (row, now) =>
        {
            if (row.Status != AgentWebhookTargetStatus.Confirmed)
            {
                row.Status = AgentWebhookTargetStatus.Confirmed;
                row.ConfirmedAt = now;
                row.ConfirmedByUserId = userId;
            }

            if (includesGuests && row.GuestsConfirmedAt is null)
            {
                row.IncludesGuests = true;
                row.GuestsConfirmedAt = now;
                row.GuestsConfirmedByUserId = userId;
            }
        }, ct);
        logger.LogInformation("Agent webhook target {TargetId} ({Host}) of org {OrgId} confirmed, guests {Guests}", target.Id, target.Host, orgId, target.GuestsConfirmedAt is not null);
        return target;
    }

    public async Task<string> NewSecretAsync(Guid orgId, string userId, Guid targetId, CancellationToken ct)
    {
        var secret = WebhookSignature.NewSecret();
        await ChangeAsync(orgId, userId, targetId, (row, _) => row.Secret = secret, ct);
        logger.LogInformation("Agent webhook target {TargetId} of org {OrgId} has a new signing secret", targetId, orgId);
        return secret;
    }

    public async Task RemoveAsync(Guid orgId, string userId, Guid targetId, CancellationToken ct)
    {
        await ChangeAsync(orgId, userId, targetId, (row, now) =>
        {
            row.Status = AgentWebhookTargetStatus.Revoked;
            row.RevokedAt = now;
        }, ct);
        logger.LogInformation("Agent webhook target {TargetId} of org {OrgId} removed", targetId, orgId);
    }

    private async Task<AgentWebhookTarget> ChangeAsync(Guid orgId, string userId, Guid targetId, Action<AgentWebhookTarget, DateTime> change, CancellationToken ct)
    {
        await AdministratorOrThrowAsync(orgId, userId, ct);
        AgentWebhookTarget? target = null;
        await InLockAsync(orgId, async () =>
        {
            target = await db.AgentWebhookTargets.FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == targetId && row.RevokedAt == null, ct)
                     ?? throw new NotFoundException("The webhook target was not found") { Code = "agent_webhook_target_not_found", MessageKey = "AgentWebhookTargetNotFound" };
            change(target, clock.GetUtcNow().UtcDateTime);
        }, ct);
        return target!;
    }

    private async Task InLockAsync(Guid orgId, Func<Task> work, CancellationToken ct)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentFlows, orgId.ToString("N")));
        await work();
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    private async Task AdministratorOrThrowAsync(Guid orgId, string userId, CancellationToken ct)
    {
        if (await reaches.ReachAsync(orgId, userId, ct) is not { IsAdministrator: true })
            throw new DomainForbiddenException("agent_webhook_administrators_only", "AgentWebhookAdministratorsOnly");
    }

    // A name and never a number: what an administrator reads and confirms is who receives the data.
    private Uri UrlOf(string? address)
    {
        var text = address?.Trim() ?? string.Empty;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = $"{Uri.UriSchemeHttps}://{text}";

        return ExternalUrlPolicy.TryParse(text, http.Value.EffectiveAllowedPorts, out var url) && url.HostNameType == UriHostNameType.Dns
               && url.Fragment.Length == 0 && url.IdnHost.Length <= AgentWebhookTarget.HostMaxLength
            ? url
            : throw new DomainRuleException("agent_webhook_address_invalid", "AgentWebhookAddressInvalid");
    }
}
