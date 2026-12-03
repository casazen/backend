using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

public sealed class OctorateMasterBoundary(
    AppDbContext db, IOptions<OctorateOptions> options, IHostEnvironment environment, IOctorateOrgScope? scope = null)
{
    private readonly OctorateEnvironment _environment = OctorateEnvironments.Of(environment);

    public Task<bool> IsManagedAsync(Guid orgId, CancellationToken ct) =>
        db.OctorateConnections.AsNoTracking().AnyAsync(c => c.OrgId == orgId && c.Environment == _environment && c.UsesMasterAccount, ct);

    public Task<bool> IsAwaitingAssignmentAsync(Guid orgId, CancellationToken ct) =>
        db.OctoratePreparations.AsNoTracking().AnyAsync(row => row.OrgId == orgId && row.Environment == _environment
            && row.Status != OctoratePreparationStatus.Ready
            && db.Properties.Any(p => p.OrgId == orgId && p.Id == row.PropertyId && p.IsActive)
            && !db.OctorateConnections.Any(c => c.OrgId == orgId && c.Environment == _environment && !c.UsesMasterAccount), ct);

    public async Task<string[]?> AssignedAsync(Guid orgId, CancellationToken ct)
    {
        var connection = await SharedConnectionAsync(orgId, ct);
        return connection is null ? null : await Assignments(orgId, connection.Id).Distinct().ToArrayAsync(ct);
    }

    public async Task<Guid> AuthorizeAsync(Guid orgId, HttpMethod method, Uri target, CancellationToken ct)
    {
        var connection = await SharedConnectionAsync(orgId, ct);
        if (connection is null)
        {
            if (scope?.PreparationAccommodationId is not null)
                throw OctorateAuthException.NotConnected();
            return orgId;
        }
        if (options.Value.MasterOrganizationId is not { } masterId || masterId == orgId)
            throw OctorateAuthException.NotConnected();

        var quotaOrg = connection.HasManagedConsent ? orgId : masterId;
        var segments = target.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var rest = Array.IndexOf(segments, "rest");
        if (rest >= 0 && segments.Skip(rest).ToArray() is ["rest", "v1", "api", "configuration"] && method == HttpMethod.Get)
            return quotaOrg;

        var accommodationId = ReadAccommodation(target, method, segments, rest);
        if (scope?.PreparationAccommodationId is { } preparing)
        {
            if (scope.OrgId != orgId || !connection.HasManagedConsent || accommodationId != preparing ||
                !IsPreparationRoute(segments, rest, method) ||
                !await db.OctoratePreparations.AnyAsync(row => row.Environment == _environment && row.OrgId == orgId &&
                    row.AccommodationId == preparing && row.Status != OctoratePreparationStatus.Ready &&
                    db.Properties.Any(property => property.OrgId == orgId && property.Id == row.PropertyId && property.IsActive), ct))
                throw OctorateAuthException.NotConnected();
            return quotaOrg;
        }

        if (accommodationId is null || !await Assignments(orgId, connection.Id).ContainsAsync(accommodationId, ct))
            throw OctorateAuthException.NotConnected();
        return quotaOrg;
    }

    private static bool IsPreparationRoute(string[] segments, int rest, HttpMethod method) =>
        rest >= 0 && segments[(rest + 1)..] switch
        {
            ["v1", "accommodation", _] => method == HttpMethod.Get,
            ["v3", "roomrates", _] => method == HttpMethod.Get || method == HttpMethod.Post,
            _ => false,
        };

    private Task<SharedConnection?> SharedConnectionAsync(Guid orgId, CancellationToken ct) =>
        db.OctorateConnections.AsNoTracking().Where(c => c.OrgId == orgId && c.Environment == _environment && c.UsesMasterAccount)
            .Select(c => new SharedConnection(c.Id, c.HasManagedConsent)).SingleOrDefaultAsync(ct);

    private sealed record SharedConnection(Guid Id, bool HasManagedConsent);

    private IQueryable<string> Assignments(Guid orgId, Guid connectionId) =>
        from mapping in db.OctorateListingMappings.AsNoTracking()
        join property in db.Properties.AsNoTracking() on mapping.PropertyId equals (Guid?)property.Id
        where mapping.OrgId == orgId && property.OrgId == orgId && mapping.ConnectionId == connectionId
            && mapping.Status == OctorateMappingStatus.Confirmed
        select mapping.OctorateAccommodationId;

    private static string? ReadAccommodation(Uri target, HttpMethod method, string[] segments, int rest)
    {
        if (rest < 0 || segments.Length <= rest + 2)
            return null;
        var route = segments[(rest + 1)..];
        if (route is ["v1", "connection"] && method == HttpMethod.Get)
        {
            var query = QueryHelpers.ParseQuery(target.Query);
            return query.TryGetValue("accommodation", out var ids) && ids.Count == 1 ? ids[0] : null;
        }
        if (route is ["v1", "connection", var action, var accommodation, _, ..]
            && (action is "external" or "mapping" || action.All(c => char.IsAsciiLetterUpper(c) || c == '_')))
            return accommodation;
        if (route is ["v1", "content", "products", var productAccommodation, _, ..])
            return productAccommodation;
        if (route is ["v1", "accommodation" or "calendar" or "chat" or "checkin" or "connection" or "guests" or "reservation", var v1, ..])
            return v1;
        if (route is ["v2", "accommodation" or "checkin" or "invoice" or "reservation" or "review", var v2, ..])
            return v2;
        if (route is ["v3", "roomrates", var v3, ..])
            return v3;
        return null;
    }
}
