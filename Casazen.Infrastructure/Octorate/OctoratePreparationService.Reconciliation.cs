using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;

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
        using (scope.Use(masterId))
        {
            if (row is { AccommodationId: not null, Status: OctoratePreparationStatus.NeedsReview, ErrorCode: RoomRequired })
            {
                OctorateEnvironments.EnsureMatches(ExpectedApiEnvironment, await client.GetConfigurationAsync(ct));
                var rooms = await client.GetRoomsAsync(row.AccommodationId, ct);
                return new(property.Address, property.City, rooms.Where(room => room.IsRoom)
                    .Select(room => new PreparationOption(room.Id, room.Name)).ToArray());
            }

            if (!CanChooseStructure(row))
                throw Invalid("octorate_preparation_reconcile");

            OctorateEnvironments.EnsureMatches(ExpectedApiEnvironment, await client.GetConfigurationAsync(ct));
            var inventory = await ReadCandidatesAsync(row, property, ct);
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
        RunBatchAsync(batchId, null, [rowId], ct, Now);

    private async Task<OctorateProperty[]> ReadCandidatesAsync(OctoratePreparation row, Property property, CancellationToken ct)
    {
        var result = new List<OctorateProperty>();
        string[] candidateIds;
        if (row.CandidateAccommodationIdsJson is null)
        {
            var inventory = await client.GetPropertiesAsync(ct);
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
                var candidate = await client.GetPropertyAsync(id, ct);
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
