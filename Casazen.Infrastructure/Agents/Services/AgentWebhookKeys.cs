using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentWebhookKeys(AppDbContext db, IAgentFlowService flows, IConfiguration configuration, TimeProvider clock, ILogger<AgentWebhookKeys> logger) : IAgentWebhookKeys
{
    public const string Route = "api/webhooks/agents";

    private const string LocalApi = "https://localhost:5001";

    public async Task<AgentWebhookAddress> GetAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        await FlowAsync(orgId, userId, flowId, toChange: false, ct);
        var trigger = await db.AgentTriggers.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == orgId && row.FlowId == flowId && row.Kind == AgentTriggerKind.Webhook, ct);
        return new AgentWebhookAddress(UrlOf(flowId), trigger is { Secret: not null, RevokedAt: null }, trigger?.LastFiredAt);
    }

    public async Task<AgentWebhookKey> CreateAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        await FlowAsync(orgId, userId, flowId, toChange: true, ct);
        var secret = WebhookSignature.NewSecret();
        await ChangeAsync(orgId, flowId, trigger =>
        {
            trigger.Secret = secret;
            trigger.RevokedAt = null;
        }, ct);
        logger.LogInformation("The webhook of agent flow {FlowId} in org {OrgId} has a new key", flowId, orgId);
        return new AgentWebhookKey(UrlOf(flowId), secret);
    }

    public async Task RevokeAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        await FlowAsync(orgId, userId, flowId, toChange: true, ct);
        await ChangeAsync(orgId, flowId, trigger =>
        {
            trigger.Secret = null;
            trigger.RevokedAt = clock.GetUtcNow().UtcDateTime;
        }, ct);
        logger.LogInformation("The key of the webhook of agent flow {FlowId} in org {OrgId} was removed", flowId, orgId);
    }

    // The address does not change with the key, so it can be shown before the first one exists. It is not a secret: without a signature it opens nothing.
    public static string PublicKeyOf(Guid flowId) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($"agent-webhook:{flowId:N}")));

    private string UrlOf(Guid flowId)
    {
        var api = configuration["App:ApiBaseUrl"]?.Trim().TrimEnd('/');
        return $"{(string.IsNullOrEmpty(api) ? LocalApi : api)}/{Route}/{PublicKeyOf(flowId)}";
    }

    private async Task FlowAsync(Guid orgId, string userId, Guid flowId, bool toChange, CancellationToken ct)
    {
        var view = await flows.GetAsync(orgId, userId, flowId, ct);
        if (toChange && !view.CanEdit)
            throw AgentErrors.NotYours();
        if (view.Definition.Triggers.All(trigger => trigger.Kind != AgentTriggerKind.Webhook))
            throw new DomainConflictException("agent_webhook_not_used", "AgentWebhookNotUsed");
    }

    private async Task ChangeAsync(Guid orgId, Guid flowId, Action<AgentTrigger> change, CancellationToken ct)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentFlows, orgId.ToString("N")));
        var trigger = await db.AgentTriggers.FirstOrDefaultAsync(row => row.OrgId == orgId && row.FlowId == flowId && row.Kind == AgentTriggerKind.Webhook, ct);
        if (trigger is null)
        {
            trigger = new AgentTrigger { OrgId = orgId, FlowId = flowId, Kind = AgentTriggerKind.Webhook, PublicKey = PublicKeyOf(flowId), CreatedAt = clock.GetUtcNow().UtcDateTime };
            db.AgentTriggers.Add(trigger);
        }

        change(trigger);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }
}
