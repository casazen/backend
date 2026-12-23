using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class ServiceRequestService
{
    public async Task<ServiceRequest> AddRequestPhotoAsync(
        Guid id,
        RequestPhotoSide side,
        Guid orgId,
        IFormFile file,
        string? caption = null,
        CancellationToken cancellationToken = default)
    {
        var request = side == RequestPhotoSide.Supplier
            ? await GetRequestForActiveSupplierOrThrow(id, orgId, cancellationToken)
            : await GetRequestOfHostOrThrow(id, orgId, cancellationToken);

        if (request.Status != ServiceRequestStatus.Richiesto)
            throw new DomainRuleException(ServiceRequestErrorCodes.InvalidTransition, ServiceRequestErrorCodes.CannotAddRequestPhotosMessageKey);

        var count = RequestPhotos.Read(request.RequestPhotosJson).Count(photo => photo.UploadedBy == side);
        if (count >= RequestPhotos.MaxPerSide)
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.PhotoLimitReached, ServiceRequestErrorCodes.PhotoLimitReachedMessageKey, RequestPhotos.MaxPerSide, count, 1);
        }

        var (clean, type) = await CleanPhotoAsync(file, cancellationToken);
        var label = RequestPhotos.NormalizeCaption(caption);
        var now = Now();
        var stored = new List<string>();
        try
        {
            foreach (var target in await PhotoTargetsAsync(request, side, cancellationToken))
            {
                var key = StorageKeys.ServiceRequestPhoto(target.Id, StorageKeys.NewFileName($"foto{ExtensionOf(type)}"));
                using (var content = new MemoryStream(clean, writable: false))
                    await fileStorage.PutAsync(StorageBucket.Private, key, content, type, cancellationToken);
                stored.Add(key);
                target.RequestPhotosJson = ServiceRequestJson.Serialize(
                    RequestPhotos.Read(target.RequestPhotosJson).Append(new RequestPhoto(Guid.NewGuid(), key, now, side, label)));
                target.UpdatedAt = now;
            }

            await SaveAsync(request, "request photo", cancellationToken);
        }
        catch
        {
            await RemoveKeysAsync(stored);
            throw;
        }

        logger.LogInformation("ServiceRequest {Id}: a photo of the request was added by the {Side}", request.Id, side);
        return request;
    }

    // The backups read the same request as the chosen supplier: each one has its own copy, because a file belongs to one request only.
    private async Task<IReadOnlyList<ServiceRequest>> PhotoTargetsAsync(ServiceRequest request, RequestPhotoSide side, CancellationToken cancellationToken)
    {
        if (side != RequestPhotoSide.Host || request.GroupId is not { } groupId)
            return [request];

        var others = await db.ServiceRequests
            .IgnoreQueryFilters()
            .Where(r => r.GroupId == groupId && r.Id != request.Id && r.OrgId == request.OrgId && r.Status == ServiceRequestStatus.Richiesto)
            .ToListAsync(cancellationToken);
        return [request, .. others];
    }

    // Re-encoded without its metadata: the position of the home is not told to a supplier who has not taken the job.
    private async Task<(byte[] Clean, string Type)> CleanPhotoAsync(IFormFile file, CancellationToken cancellationToken)
    {
        var type = await ValidatePhotoAsync(file, cancellationToken);
        using var raw = new MemoryStream();
        await using (var content = file.OpenReadStream())
            await content.CopyToAsync(raw, cancellationToken);

        var clean = ShowcaseImageSanitizer.Clean(raw.ToArray(), type) ?? throw PhotoInvalid(DisplayName(file));
        return (clean, type);
    }

    private static string ExtensionOf(string contentType) => contentType switch
    {
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ => ".jpg",
    };
}
