using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Octorate;

public sealed record PreparationOption(string Id, string? Name, string? Address = null, string? City = null);
public sealed record PreparationOptions(string Address, string City, IReadOnlyList<PreparationOption> Items);

public sealed partial class OctoratePreparationService
{
    private const string RoomRequired = "octorate_preparation_product_required";

    public async Task<PreparationOptions> GetOptionsAsync(Guid batchId, Guid rowId, CancellationToken ct)
    {
        var row = await Rows.AsNoTracking().SingleOrDefaultAsync(r => r.BatchId == batchId && r.Id == rowId, ct) ?? throw MissingRow();
        var property = await ReadPropertyAsync(row, ct);
        var (masterId, billingNetwork) = Settings();
        var roomAccommodation = row.Status == OctoratePreparationStatus.NeedsReview && row.ErrorCode == RoomRequired
            ? row.AccommodationId : null;
        if (roomAccommodation is null && !CanChooseStructure(row))
            throw Invalid("octorate_preparation_reconcile");

        var hasCreationGrant = HasCreationGrant(row);
        var configuration = hasCreationGrant ? await client.GetPlatformConfigurationAsync(ct) :
            await ReadForStaffAsync(masterId, null, channel => channel.GetConfigurationAsync(ct));
        OctorateEnvironments.EnsureMatches(ExpectedApiEnvironment, configuration);
        if (roomAccommodation is not null)
        {
            var usePreparation = hasCreationGrant || (await ManagedConsentVersionAsync(row.OrgId, ct)).HasValue;
            var rooms = await ReadForStaffAsync(usePreparation ? row.OrgId : masterId, usePreparation ? roomAccommodation : null,
                channel => channel.GetRoomsAsync(roomAccommodation, ct));
            return new(property.Address, property.City, rooms.Where(room => room.IsRoom)
                .Select(room => new PreparationOption(room.Id, room.Name)).ToArray());
        }

        var inventory = await ReadForStaffAsync(masterId, null, channel => ReadCandidatesAsync(channel, row, property, ct));
        var matches = inventory.Where(candidate => Matches(property, candidate)
            && candidate.NetworkAccessEnabled != false
            && (candidate.BillingNetworkName is null || candidate.BillingNetworkName == billingNetwork)).ToArray();
        var ids = matches.Select(candidate => candidate.Id).ToArray();
        var claimed = await Rows.Where(other => other.AccommodationId != null && ids.Contains(other.AccommodationId))
            .Select(other => other.AccommodationId!).Concat(ConfirmedMappings.Where(mapping => ids.Contains(mapping.OctorateAccommodationId))
                .Select(mapping => mapping.OctorateAccommodationId)).ToListAsync(ct);
        var unavailable = claimed.ToHashSet(StringComparer.Ordinal);
        return new(property.Address, property.City, matches.Where(candidate => !unavailable.Contains(candidate.Id))
            .Select(candidate => new PreparationOption(candidate.Id, candidate.Name, candidate.Address, candidate.City)).ToArray());
    }

    // Unlike a job, an administrative request can already be scoped to the operator's organization.
    // Derive the credential's organization from the saved preparation and give the read its own tenant scope.
    private async Task<T> ReadForStaffAsync<T>(Guid orgId, string? accommodationId, Func<IOctorateApiClient, Task<T>> read)
    {
        using var services = staffScopes?.CreateScope();
        var provider = services?.ServiceProvider;
        provider?.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var readingScope = provider?.GetRequiredService<IOctorateOrgScope>() ?? scope;
        using var operation = accommodationId is null ? readingScope.Use(orgId) : readingScope.UsePreparation(orgId, accommodationId);
        return await read(provider?.GetRequiredService<IOctorateApiClient>() ?? client);
    }

    public async Task SelectRoomAsync(Guid batchId, Guid rowId, string roomId, CancellationToken ct)
    {
        await using var operation = await LockAsync(batchId, ct);
        var row = await Rows.SingleOrDefaultAsync(r => r.BatchId == batchId && r.Id == rowId, ct) ?? throw MissingRow();
        if (row.ProductSelectionId == roomId && row.Status is OctoratePreparationStatus.WaitingForLicense or OctoratePreparationStatus.Ready)
            return;
        if (row is not { AccommodationId: not null, Status: OctoratePreparationStatus.NeedsReview, ErrorCode: RoomRequired })
            throw Invalid(RoomRequired);

        var available = await GetOptionsAsync(batchId, rowId, ct);
        if (!available.Items.Any(room => room.Id == roomId))
            throw Invalid(RoomRequired);
        row.ProductSelectionId = roomId;
        await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, null, ct);
    }

    public Task VerifySelectionAsync(Guid batchId, Guid rowId, CancellationToken ct) =>
        VerifySelectionsAsync(batchId, [rowId], ct);

    public Task VerifySelectionsAsync(Guid batchId, Guid[] rowIds, CancellationToken ct) =>
        RunBatchAsync(batchId, null, rowIds, ct, Now);

    private static async Task<OctorateProperty[]> ReadCandidatesAsync(IOctorateApiClient channel, OctoratePreparation row, Property property, CancellationToken ct)
    {
        var result = new List<OctorateProperty>();
        string[] candidateIds;
        if (row.CandidateAccommodationIdsJson is null)
        {
            var inventory = await channel.GetPropertiesAsync(ct);
            var matching = inventory.Where(candidate => NameAndAddressMatch(property, candidate)).ToArray();
            result.AddRange(matching.Where(candidate => !string.IsNullOrWhiteSpace(candidate.City)));
            candidateIds = matching.Where(candidate => string.IsNullOrWhiteSpace(candidate.City)).Select(candidate => candidate.Id).ToArray();
        }
        else
        {
            candidateIds = JsonSerializer.Deserialize<string[]>(row.CandidateAccommodationIdsJson) ?? [];
        }

        foreach (var id in candidateIds)
        {
            try
            {
                var candidate = await channel.GetPropertyAsync(id, ct);
                if (candidate.Id == id)
                    result.Add(candidate);
            }
            catch (OctorateNotFoundException)
            {
                // The provider may have removed a candidate since the preparation last ran.
            }
        }
        return [.. result];
    }

    private static NotFoundException MissingRow() =>
        new("Preparation row not found.") { Code = "octorate_preparation_not_found" };

    private static bool CanChooseStructure(OctoratePreparation row) =>
        row.AccommodationId is null && (row.Status == OctoratePreparationStatus.ReconcileCreation ||
            (row.Status == OctoratePreparationStatus.NeedsReview && row.ErrorCode is null or
                "octorate_preparation_creation_uncertain" or "octorate_preparation_candidate_found" or CreationPreconditionFailed or LegacyCreationPreconditionFailed));

    private static string? SelectRoom(OctorateRoom[] products, string propertyName, string? selectedId)
    {
        var rooms = products.Where(room => room.IsRoom).ToArray();
        if (selectedId is not null)
            return rooms.Any(room => room.Id == selectedId) ? selectedId : null;
        if (rooms.Length == 1)
            return rooms[0].Id;
        var matches = rooms.Where(room => string.Equals(room.Name, propertyName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }
}
