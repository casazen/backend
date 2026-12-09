using System.Text.Json;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Meta;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Jobs;

// Meta asks apps that do not use its SDKs to check their tokens at least daily: a revoked Page token is found here even when nobody publishes, so
// the host sees the reconnect banner before the next «Pubblica». It also deletes the link sessions left half done, with their user tokens.
public sealed class SocialConnectionCheckJob(AppDbContext db, MetaGraphClient graph, IOptions<MetaSocialOptions> options, IFeatureFlags flags,
    TimeProvider clock, ILogger<SocialConnectionCheckJob> logger)
{
    public const string ExpiringSoon = "meta_token_expiring";

    public async Task RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await db.MarketingSocialLinkSessions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(s => s.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        if (!options.Value.IsConfigured || !flags.IsEnabled(FeatureFlags.MarketingSocialPublishing)) return;

        var connections = await db.MarketingSocialConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(c => c.Provider == SocialOptions.Meta && c.ReconnectRequiredAt == null).ToListAsync(ct);
        foreach (var connection in connections)
        {
            var check = await graph.DebugTokenAsync(connection.ProfileKey, ct);
            if (!check.Ok || !check.Body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
            if (!data.TryGetProperty("is_valid", out var valid) || valid.ValueKind != JsonValueKind.True)
            {
                connection.ReconnectRequiredAt = now;
                connection.LastError = "meta_token_invalid";
                logger.LogWarning("Meta connection of org {OrgId} no longer valid: a new login is needed", connection.OrgId);
                continue;
            }

            connection.CheckedAt = now;
            if (data.TryGetProperty("expires_at", out var expires) && expires.TryGetInt64(out var seconds) && seconds > 0 &&
                DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime < now.AddDays(7))
                connection.LastError = ExpiringSoon;
        }

        await db.SaveChangesAsync(ct);
    }
}
