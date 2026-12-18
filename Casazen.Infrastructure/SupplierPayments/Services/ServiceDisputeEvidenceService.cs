using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.SupplierPayments.Services;

public sealed class ServiceDisputeEvidenceService(
    AppDbContext db,
    IFileStorage storage,
    IFeatureFlags features,
    IServiceRequestService serviceRequests,
    ILogger<ServiceDisputeEvidenceService> logger,
    TimeProvider? clock = null) : IServiceDisputeEvidenceService
{
    private static readonly string[] AcceptedTypes = ["image/png", "image/jpeg", "image/webp"];

    private DateTime Now() => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<ServiceDisputePhoto>> AddPhotoAsync(
        Guid serviceRequestId,
        ServiceDisputeParty party,
        Guid? partyOrgId,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!features.IsEnabled(FeatureFlags.ServiceDisputeEvidence))
            throw ServiceDisputeErrors.DisputeNotFound();

        var (clean, type) = await ReadImageAsync(content, cancellationToken);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.ServiceRequestPayment, serviceRequestId.ToString("N")));

        var dispute = await LatestOfPartyAsync(serviceRequestId, party, partyOrgId, tracking: true, cancellationToken)
                      ?? throw ServiceDisputeErrors.DisputeNotFound();
        if (!ServiceDisputeRules.IsOpen(dispute.Status))
            throw ServiceDisputeErrors.DisputeNotOpen();

        var photos = ServiceDisputeEvidence.Read(dispute.EvidenceJson).ToList();
        // A photo sent twice (a retry on a slow connection, the same picture chosen again) is kept once and does not use a place of the side.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(clean));
        if (photos.Any(p => p.Side == party && p.Sha256 == hash))
            return photos;

        if (!ServiceDisputeEvidence.HasRoom(photos, party))
            throw ServiceDisputeErrors.PhotosAtLimit();

        var now = Now();
        var photo = new ServiceDisputePhoto(Guid.NewGuid(), party, type, now, hash);
        using (var stream = new MemoryStream(clean, writable: false))
            await storage.PutAsync(StorageBucket.Private, ServiceDisputeEvidence.StorageKey(dispute.SupplierOrgId, dispute.Id, photo), stream, type, cancellationToken);

        photos.Add(photo);
        dispute.EvidenceJson = ServiceDisputeEvidence.Write(photos);
        dispute.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Dispute {DisputeId}: the {Party} added a photo ({Count} on its side)", dispute.Id, party, photos.Count(p => p.Side == party));
        return photos;
    }

    public async Task<ServiceRequestPhotoContent?> OpenPhotoAsync(
        Guid serviceRequestId,
        ServiceDisputeParty party,
        Guid? partyOrgId,
        Guid photoId,
        CancellationToken cancellationToken = default)
    {
        var dispute = await LatestOfPartyAsync(serviceRequestId, party, partyOrgId, tracking: false, cancellationToken);
        return dispute is null ? null : await OpenAsync(dispute, photoId, cancellationToken);
    }

    public async Task<ServiceRequestPhotoContent?> OpenWorkPhotoForPayerAsync(Guid serviceRequestId, Guid photoId, CancellationToken cancellationToken = default)
    {
        var request = await db.ServiceRequests.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(r => r.Id == serviceRequestId, cancellationToken);
        return request is null ? null : await serviceRequests.OpenWorkPhotoAsync(request, photoId, cancellationToken);
    }

    public async Task<ServiceRequestPhotoContent?> OpenPhotoForAdminAsync(Guid disputeId, Guid photoId, CancellationToken cancellationToken = default)
    {
        var dispute = await db.ServicePaymentDisputes.AsNoTracking().Where(d => d.Id == disputeId).FirstOrDefaultAsync(cancellationToken);
        return dispute is null ? null : await OpenAsync(dispute, photoId, cancellationToken);
    }

    public async Task<ServiceRequestPhotoContent?> OpenWorkPhotoForAdminAsync(Guid disputeId, Guid photoId, CancellationToken cancellationToken = default)
    {
        var requestId = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Id == disputeId)
            .Select(d => (Guid?)d.ServiceRequestId)
            .FirstOrDefaultAsync(cancellationToken);
        if (requestId is null)
            return null;

        var request = await db.ServiceRequests.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId, cancellationToken);
        return request is null ? null : await serviceRequests.OpenWorkPhotoAsync(request, photoId, cancellationToken);
    }

    private async Task<ServicePaymentDispute?> LatestOfPartyAsync(
        Guid serviceRequestId,
        ServiceDisputeParty party,
        Guid? partyOrgId,
        bool tracking,
        CancellationToken cancellationToken)
    {
        var disputes = tracking
            ? db.ServicePaymentDisputes.Where(d => d.ServiceRequestId == serviceRequestId)
            : db.ServicePaymentDisputes.AsNoTracking().Where(d => d.ServiceRequestId == serviceRequestId);
        // A payer without an org is the private customer of a showcase, whose access the caller proved with the booking's code and e-mail.
        disputes = party == ServiceDisputeParty.Supplier
            ? disputes.Where(d => partyOrgId != null && d.SupplierOrgId == partyOrgId)
            : partyOrgId is null
                ? disputes.Where(d => d.ServiceRequestPayment.PayerKind == ServicePayerKind.Private && d.ServiceRequestPayment.PayerOrgId == null)
                : disputes.Where(d => d.ServiceRequestPayment.PayerKind == ServicePayerKind.Host && d.ServiceRequestPayment.PayerOrgId == partyOrgId);
        return await disputes.OrderByDescending(d => d.OpenedAt).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<ServiceRequestPhotoContent?> OpenAsync(ServicePaymentDispute dispute, Guid photoId, CancellationToken cancellationToken)
    {
        var photo = ServiceDisputeEvidence.Read(dispute.EvidenceJson).FirstOrDefault(p => p.Id == photoId);
        if (photo is null)
            return null;

        var stream = await storage.OpenReadAsync(
            StorageBucket.Private, ServiceDisputeEvidence.StorageKey(dispute.SupplierOrgId, dispute.Id, photo), cancellationToken);
        if (stream is null)
        {
            logger.LogWarning("Dispute {DisputeId}: the file of photo {PhotoId} is missing from the storage", dispute.Id, photoId);
            return null;
        }

        var extension = photo.ContentType switch
        {
            "image/png" => "png",
            "image/webp" => "webp",
            _ => "jpg",
        };
        return new ServiceRequestPhotoContent(stream, photo.ContentType, $"segnalazione-{photo.Id:N}.{extension}");
    }

    // The same checks as the other photos people upload: a real image of an accepted type, re-encoded without its metadata (no GPS position of the
    // home), within the size limits.
    private static async Task<(byte[] Clean, string Type)> ReadImageAsync(Stream content, CancellationToken cancellationToken)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[32768];
        int count;
        while ((count = await content.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (bytes.Length + count > ServiceDisputeEvidence.MaxPhotoBytes)
                throw ServiceDisputeErrors.PhotoNotValid();

            await bytes.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }

        var raw = bytes.ToArray();
        var type = ImageSignature.Detect(raw);
        if (type is null || !AcceptedTypes.Contains(type))
            throw ServiceDisputeErrors.PhotoNotValid();

        var clean = ShowcaseImageSanitizer.Clean(raw, type) ?? throw ServiceDisputeErrors.PhotoNotValid();
        using var imageStream = new MemoryStream(clean, writable: false);
        var dimensions = await ImageSizeReader.ReadAsync(imageStream, cancellationToken);
        if (dimensions is not { } size
            || size.Width > ShowcaseMediaLimits.MaxSidePixels
            || size.Height > ShowcaseMediaLimits.MaxSidePixels
            || (long)size.Width * size.Height > ShowcaseMediaLimits.MaxPixels)
        {
            throw ServiceDisputeErrors.PhotoNotValid();
        }

        return (clean, type);
    }
}
