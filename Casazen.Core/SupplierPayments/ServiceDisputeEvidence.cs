using System.Text.Json;
using Casazen.Core.SupplierPayments.Enums;

namespace Casazen.Core.SupplierPayments;

public sealed record ServiceDisputePhoto(Guid Id, ServiceDisputeParty Side, string ContentType, DateTime AddedAt, string? Sha256 = null);

public static class ServiceDisputeEvidence
{
    public const int MaxPhotosPerSide = 3;

    public const int MaxPhotoBytes = 4 * 1024 * 1024;

    public const string EmptyJson = "[]";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ServiceDisputePhoto> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<ServiceDisputePhoto>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Write(IEnumerable<ServiceDisputePhoto> photos) => JsonSerializer.Serialize(photos.ToList(), Json);

    public static bool HasRoom(IReadOnlyList<ServiceDisputePhoto> photos, ServiceDisputeParty side) =>
        photos.Count(p => p.Side == side) < MaxPhotosPerSide;

    // Both parties see every photo of the dispute: it is the evidence of a two-sided disagreement, and the payer's home was already open to the supplier.
    public static string StorageKey(Guid supplierOrgId, Guid disputeId, ServiceDisputePhoto photo) =>
        $"service-disputes/{supplierOrgId:N}/{disputeId:N}/{SideName(photo.Side)}/{photo.Id:N}";

    public static string SideName(ServiceDisputeParty side) => side == ServiceDisputeParty.Supplier ? "supplier" : "payer";
}
