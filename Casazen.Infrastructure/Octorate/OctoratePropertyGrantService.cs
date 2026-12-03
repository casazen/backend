using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Casazen.Infrastructure.Octorate;

public sealed class OctoratePropertyGrantService(
    IServiceScopeFactory scopes,
    ITenantContext tenant,
    IHostEnvironment host,
    TimeProvider timeProvider)
{
    public Task<string> GetAsync(Guid orgId, Guid preparationId, CancellationToken ct) =>
        ReadAsync(orgId, preparationId, null, ct);

    public Task<string> RefreshRejectedAsync(Guid orgId, Guid preparationId, string rejectedToken, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(rejectedToken);
        return ReadAsync(orgId, preparationId, rejectedToken, ct);
    }

    private async Task<string> ReadAsync(Guid orgId, Guid preparationId, string? rejectedToken, CancellationToken ct)
    {
        if (orgId == Guid.Empty || preparationId == Guid.Empty || (tenant.FilterEnabled && tenant.OrgId != orgId))
            throw OctorateAuthException.NotConnected();

        // The preparation job may still be tracking the property and its mapping. Commit a provider-issued
        // replacement independently so a later room or mapping failure cannot roll a successful refresh back.
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var db = services.GetRequiredService<AppDbContext>();
        var environment = OctorateEnvironments.Of(host);
        var grants = db.OctoratePreparations.Where(row => row.Id == preparationId && row.OrgId == orgId
            && row.Environment == environment && row.AccommodationId != null && row.EncryptedRefreshToken != null
            && db.Properties.Any(p => p.Id == row.PropertyId && p.OrgId == orgId && p.IsActive));

        var cached = await grants.AsNoTracking().Select(row => new { row.EncryptedAccessToken, row.TokenExpiresAt })
            .SingleOrDefaultAsync(ct) ?? throw OctorateAuthException.NotConnected();
        if (IsReusable(cached.EncryptedAccessToken, cached.TokenExpiresAt, rejectedToken))
            return cached.EncryptedAccessToken!;

        // A second refresh can invalidate the first unused access token. Re-read inside the per-property lock,
        // including on another server, and reuse the access token that won the race.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OctorateTokenRefresh, $"preparation:{preparationId:N}"));
        var grant = await grants.SingleOrDefaultAsync(ct) ?? throw OctorateAuthException.NotConnected();
        if (IsReusable(grant.EncryptedAccessToken, grant.TokenExpiresAt, rejectedToken))
            return grant.EncryptedAccessToken!;

        if (string.IsNullOrWhiteSpace(grant.EncryptedRefreshToken))
            throw OctorateAuthException.NotConnected();

        var identity = services.GetRequiredService<OctorateTokenService>();
        try
        {
            var result = await identity.CallRefreshAsync(orgId, preparationId, grant.EncryptedRefreshToken, ct);
            if (result.Tokens is not { } tokens)
                throw OctorateAuthException.Refused(result.StatusCode);
            if (string.IsNullOrWhiteSpace(tokens.AccessToken))
                throw new OctorateServerException(result.StatusCode);

            grant.EncryptedAccessToken = tokens.AccessToken;
            grant.TokenExpiresAt = tokens.ExpiresAt ?? timeProvider.GetUtcNow().UtcDateTime.AddHours(1);
            if (!string.IsNullOrEmpty(tokens.RefreshToken))
                grant.EncryptedRefreshToken = tokens.RefreshToken;
        }
        catch (OctorateException ex)
        {
            ex.FromPropertyRefresh = true;
            throw;
        }

        // Octorate has already issued these credentials even if the caller cancelled after the exchange.
        await db.SaveChangesAsync(CancellationToken.None);
        if (transaction is not null)
            await transaction.CommitAsync(CancellationToken.None);
        return grant.EncryptedAccessToken!;
    }

    private bool IsReusable(string? accessToken, DateTime? expiresAt, string? rejectedToken) =>
        !string.IsNullOrEmpty(accessToken) && expiresAt > timeProvider.GetUtcNow().UtcDateTime + OctorateTokenService.RefreshWindow
        && (rejectedToken is null || !OctorateTokenService.SameToken(accessToken, rejectedToken));
}
