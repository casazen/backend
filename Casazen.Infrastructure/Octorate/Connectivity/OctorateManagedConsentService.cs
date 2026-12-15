using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

public sealed record ManagedConsentPreparation(Guid BatchId, Guid RowId, string AccommodationId);
public sealed record OctorateManagedConsentResult(int VerifiedCount, IReadOnlyList<ManagedConsentPreparation> Pending);

public sealed class OctorateManagedConsentRefusedException(int status, string? upstreamType, string? accommodationId)
    : OctorateException("octorate_managed_consent_refused", "OctorateManagedConsentRefused", 409, status)
{
    public string? UpstreamType { get; } = upstreamType;
    public string? AccommodationId { get; } = accommodationId;
}

/// <summary>Staff consent verifies only accommodations already recorded for this agency. A network user's grant
/// may cover other agencies, so the existing managed boundary remains in force after the exchange.</summary>
public sealed class OctorateManagedConsentService(
    AppDbContext db,
    OctorateConnectService connect,
    IOctorateTokenService tokens,
    IHttpClientFactory httpClientFactory,
    IOptions<OctorateOptions> options,
    IHostEnvironment host,
    OctorateRateLimiter rateLimiter)
{
    public const string HttpClientName = "OctorateManagedConsent";
    private readonly OctorateEnvironment _environment = OctorateEnvironments.Of(host);

    public async Task<string> StartAsync(Guid orgId, string userId, CancellationToken ct)
    {
        await TargetsAsync(orgId, ct);
        return await connect.StartAsync(orgId, userId, true, ct);
    }

    public async Task<OctorateManagedConsentResult> CompleteAsync(Guid orgId, string userId, string code, string state, CancellationToken ct)
    {
        var targets = await TargetsAsync(orgId, ct);
        var exchanged = await connect.ExchangeConsentAsync(orgId, userId, code, state, true, ct);

        using var http = httpClientFactory.CreateClient(HttpClientName);
        var configuration = await ReadAsync(http, orgId, exchanged, code, null, ct);
        var expected = OctorateEnvironments.ExpectedApiEnvironment(_environment, options.Value.AllowProductionApiInTest);
        if (!OctorateEnvironments.Matches(expected, OctorateHttp.StringOf(configuration, "environment")))
            throw new OctorateWrongEnvironmentException(null);

        foreach (var id in targets.Accommodations)
        {
            var data = await ReadAsync(http, orgId, exchanged, code, id, ct);
            if (!string.Equals(OctorateHttp.StringOf(data, "id"), id, StringComparison.Ordinal))
                throw new OctorateServerException(null);
        }

        // Do not hold a database transaction open while waiting for the provider. Serialize the final
        // scope check and token installation with the job that assigns a confirmed accommodation.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PropertyPreparation, $"assignment-org:{_environment}:{orgId:N}"));
        var current = await TargetsAsync(orgId, ct);
        if (!current.Accommodations.SetEquals(targets.Accommodations))
            throw Unavailable();

        await tokens.SaveManagedConsentAsync(orgId, exchanged, ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return new(current.Accommodations.Count, current.Pending);
    }

    private async Task<(SortedSet<string> Accommodations, List<ManagedConsentPreparation> Pending)> TargetsAsync(Guid orgId, CancellationToken ct)
    {
        if (options.Value.MasterOrganizationId is not { } master || master == Guid.Empty || orgId == Guid.Empty || orgId == master)
            throw Unavailable();

        var connections = db.OctorateConnections.AsNoTracking().Where(c => c.OrgId == orgId && c.Environment == _environment);
        if (await connections.AnyAsync(c => !c.UsesMasterAccount, ct))
            throw Unavailable();

        var known = await (from row in db.OctoratePreparations.AsNoTracking()
                           join p in db.Properties on row.PropertyId equals p.Id
                           where row.OrgId == orgId && row.Environment == _environment && row.AccommodationId != null
                               && row.Status != OctoratePreparationStatus.Ready && p.OrgId == orgId && p.IsActive && p.RentalMode == RentalMode.Short
                           select new { row.BatchId, row.Id, row.AccommodationId, row.Status }).ToListAsync(ct);
        var confirmed = await (from link in db.OctorateListingMappings.AsNoTracking()
                               join c in connections on link.ConnectionId equals c.Id
                               join p in db.Properties on link.PropertyId equals (Guid?)p.Id
                               where c.UsesMasterAccount && link.OrgId == orgId && p.OrgId == orgId
                                   && link.Status == OctorateMappingStatus.Confirmed
                               select link.OctorateAccommodationId).ToListAsync(ct);
        var ids = new SortedSet<string>(confirmed, StringComparer.Ordinal);
        ids.UnionWith(known.Select(row => row.AccommodationId!));
        if (ids.Count == 0 || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > OctorateApiClient.MaxAccommodationIdLength
            || id is "." or ".." || id.Contains('/') || id.Contains('\\')))
            throw Unavailable();

        var pending = known.Where(row => row.Status == OctoratePreparationStatus.WaitingForLicense)
            .Select(row => new ManagedConsentPreparation(row.BatchId, row.Id, row.AccommodationId!)).ToList();
        return (ids, pending);
    }

    private async Task<JsonElement> ReadAsync(HttpClient http, Guid orgId, OctorateTokenResponse exchanged, string code, string? id, CancellationToken ct)
    {
        if (!await rateLimiter.TryAcquireAsync(orgId))
            throw new OctorateRateLimitException(null);
        var path = id is null ? "/rest/v1/api/configuration" : $"/rest/v1/accommodation/{Uri.EscapeDataString(id)}";
        var baseUrl = options.Value.ApiBaseUrl!.Trim().TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get, OctorateHttp.Address(baseUrl, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", exchanged.AccessToken!);
        try
        {
            using var response = await http.SendAsync(request, ct);
            var status = (int)response.StatusCode;
            var body = await OctorateHttp.ReadBodyAsync(response, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    var type = OctorateHttp.ReadError(body).Type;
                    // Only an error identifier can enter the staff support response. Bodies, details and suggestions may contain guest data.
                    var safeType = OctorateHttp.SafeErrorType(type, exchanged.AccessToken, exchanged.RefreshToken, code, options.Value.ClientSecret);
                    throw new OctorateManagedConsentRefusedException(status, safeType, id);
                }
                throw OctorateApiClient.ErrorOf(status, OctorateHttp.ReadError(body).Type, body);
            }
            using var data = JsonDocument.Parse(body);
            return OctorateApiClient.Unwrap(data.RootElement).Clone();
        }
        catch (JsonException ex)
        {
            throw new OctorateServerException(null, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new OctorateServerException(null, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new OctorateServerException(null, ex);
        }
    }

    private static DomainRuleException Unavailable() => new("octorate_managed_consent_unavailable", "OctorateManagedConsentUnavailable");
}
