using Casazen.Core.Services;

namespace Casazen.Infrastructure.Octorate;

public sealed partial class OctorateApiClient
{
    public async Task<OctorateRawAnswer> GetRawAsync(string pathAndQuery, Guid? preparationId, CancellationToken ct)
    {
        if (!pathAndQuery.StartsWith("/rest/v1/", StringComparison.Ordinal) && !pathAndQuery.StartsWith("/rest/v2/", StringComparison.Ordinal))
            throw new ArgumentException("Only a path of the Octorate API can be read", nameof(pathAndQuery));

        HttpRequestMessage CreateRequest() => new(HttpMethod.Get, Address(pathAndQuery));
        // A catalog under meta is the same for every account and names no structure, so the boundary has no structure to check: the
        // application's own token reads it.
        if (preparationId is null && pathAndQuery.StartsWith("/rest/v1/meta/", StringComparison.Ordinal))
        {
            var catalog = await SendAsync(CreateRequest, "raw-read", PlatformCaller(), ct, returnFirstResponse: true);
            return new OctorateRawAnswer(Address(pathAndQuery), catalog.StatusCode, catalog.Body, catalog.RequestId, false);
        }

        var orgId = orgScope.OrgId;
        // The boundary still decides whether the org may call the path at all; only the token is then the one asked for, so the two can be compared.
        var routed = await AuthorizeAsync(orgId, CreateRequest, ct);
        var grant = routed with { PreparationId = preparationId };
        var answer = await SendAsync(CreateRequest, "raw-read", CallerOf(orgId, grant), ct, returnFirstResponse: true);
        return new OctorateRawAnswer(Address(pathAndQuery), answer.StatusCode, answer.Body, answer.RequestId, preparationId.HasValue);
    }
}
