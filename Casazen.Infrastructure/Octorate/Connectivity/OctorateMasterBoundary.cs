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

public readonly record struct OctorateRequestGrant(Guid QuotaOrgId, Guid? PreparationId = null);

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
        var connection = await ConnectionAsync(orgId, ct);
        return connection is { UsesMasterAccount: true }
            ? await Assignments(orgId, connection.Id).Select(m => m.OctorateAccommodationId).Distinct().ToArrayAsync(ct)
            : null;
    }

    public async Task<OctorateRequestGrant> AuthorizeAsync(Guid orgId, HttpMethod method, Uri target, CancellationToken ct)
    {
        var connection = await ConnectionAsync(orgId, ct);
        var preparing = scope?.PreparationAccommodationId;
        if (preparing is null && connection is not { UsesMasterAccount: true })
            return new(orgId);
        if (options.Value.MasterOrganizationId is not { } masterId || masterId == Guid.Empty || masterId == orgId
            || connection is { UsesMasterAccount: false } or { Status: not OctorateConnectionStatus.Connected })
            throw OctorateAuthException.NotConnected();

        var segments = target.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var rest = Array.IndexOf(segments, "rest");
        var accommodationId = ReadAccommodation(target, method, segments, rest, scope?.AddressedAccommodationId);
        if (preparing is not null)
        {
            if (scope!.OrgId != orgId || accommodationId != preparing || !IsPreparationRoute(segments, rest, method))
                throw OctorateAuthException.NotConnected();
            var pending = await ActivePreparations(orgId, preparing)
                .Where(row => row.Status != OctoratePreparationStatus.Ready)
                .Select(row => new { row.Id, HasGrant = row.EncryptedRefreshToken != null })
                .SingleOrDefaultAsync(ct);
            if (pending is null)
                throw OctorateAuthException.NotConnected();
            if (connection?.HasManagedConsent == true)
                return new(orgId);
            if (!pending.HasGrant)
                throw OctorateAuthException.NotConnected();
            return new(orgId, pending.Id);
        }

        var orgGrant = new OctorateRequestGrant(connection!.HasManagedConsent ? orgId : masterId);
        if (rest >= 0 && method == HttpMethod.Get && segments[rest..] is ["rest", "v1", "api", "configuration"] or ["rest", "v2", "checkin", "city", _])
            return orgGrant;
        if (accommodationId is null)
            throw OctorateAuthException.NotConnected();
        var propertyId = await Assignments(orgId, connection.Id).Where(m => m.OctorateAccommodationId == accommodationId)
            .Select(m => m.PropertyId).SingleOrDefaultAsync(ct);
        if (propertyId is null)
            throw OctorateAuthException.NotConnected();
        if (connection.HasManagedConsent)
            return orgGrant;

        // A later reassignment must never inherit the creation credential of the previous property.
        var preparationId = await ActivePreparations(orgId, accommodationId)
            .Where(row => row.PropertyId == propertyId && row.Status == OctoratePreparationStatus.Ready && row.EncryptedRefreshToken != null)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(ct);
        if (preparationId.HasValue)
            return new(orgId, preparationId);
        // These routes name rooms, not the accommodation: only a token scoped to the accommodation keeps them inside it.
        if (IsAddressedRoute(segments, rest, method))
            throw OctorateAuthException.NotConnected();
        return orgGrant;
    }

    private static bool IsAddressedRoute(string[] segments, int rest, HttpMethod method) =>
        rest >= 0 && segments[(rest + 1)..] switch
        {
            ["v1", "calendar", "bulk"] => method == HttpMethod.Post,
            _ => false,
        };

    private IQueryable<OctoratePreparation> ActivePreparations(Guid orgId, string accommodationId) =>
        db.OctoratePreparations.AsNoTracking().Where(row => row.OrgId == orgId && row.Environment == _environment
            && row.AccommodationId == accommodationId && db.Properties.Any(property =>
                property.OrgId == orgId && property.Id == row.PropertyId && property.IsActive && property.RentalMode == RentalMode.Short));

    private static bool IsPreparationRoute(string[] segments, int rest, HttpMethod method) =>
        rest >= 0 && segments[(rest + 1)..] switch
        {
            ["v1", "accommodation", _] => method == HttpMethod.Get,
            ["v3", "roomrates", _] => method == HttpMethod.Get || method == HttpMethod.Post,
            _ => false,
        };

    private Task<Connection?> ConnectionAsync(Guid orgId, CancellationToken ct) =>
        db.OctorateConnections.AsNoTracking().Where(c => c.OrgId == orgId && c.Environment == _environment)
            .Select(c => new Connection(c.Id, c.UsesMasterAccount, c.HasManagedConsent, c.Status)).SingleOrDefaultAsync(ct);

    private sealed record Connection(Guid Id, bool UsesMasterAccount, bool HasManagedConsent, OctorateConnectionStatus Status);

    private IQueryable<OctorateListingMapping> Assignments(Guid orgId, Guid connectionId) =>
        from mapping in db.OctorateListingMappings.AsNoTracking()
        join property in db.Properties.AsNoTracking() on mapping.PropertyId equals (Guid?)property.Id
        where mapping.OrgId == orgId && property.OrgId == orgId && property.IsActive && mapping.ConnectionId == connectionId
            && mapping.Status == OctorateMappingStatus.Confirmed
        select mapping;

    private static string? ReadAccommodation(Uri target, HttpMethod method, string[] segments, int rest, string? addressed)
    {
        if (rest < 0 || segments.Length <= rest + 2)
            return null;
        if (IsAddressedRoute(segments, rest, method))
            return addressed;
        var route = segments[(rest + 1)..];
        // A subscription names no structure: it is made with the token of the one the job addressed, which must be the org's.
        if (route is ["v1", "subscription", ..])
            return addressed;
        if (route is ["v1", "accommodation", "recentMessages"] && method == HttpMethod.Get)
        {
            var query = QueryHelpers.ParseQuery(target.Query);
            return query.TryGetValue("property", out var ids) && ids.Count == 1 ? ids[0] : null;
        }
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
        if (route is ["v1", "accommodation" or "calendar" or "chat" or "checkin" or "connection" or "guests" or "pms" or "reservation", var v1, ..])
            return v1;
        if (route is ["v2", "accommodation" or "checkin" or "invoice" or "reservation" or "review", var v2, ..])
            return v2;
        if (route is ["v3", "roomrates", var v3, ..])
            return v3;
        return null;
    }
}
