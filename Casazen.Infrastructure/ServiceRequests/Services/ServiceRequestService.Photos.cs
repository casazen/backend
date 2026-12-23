using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class ServiceRequestService
{
    public async Task<ServiceRequest> AddWorkPhotosAsync(
        Guid id,
        Guid supplierOrgId,
        IReadOnlyList<IFormFile> photos,
        WorkPhotoPhase phase = WorkPhotoPhase.After,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(photos);
        if (photos.Count == 0)
            throw new ArgumentException("At least one photo is needed.", nameof(photos));

        var request = await GetRequestForActiveSupplierOrThrow(id, supplierOrgId, cancellationToken);

        if (request.Status is not (ServiceRequestStatus.PresoInCarico or ServiceRequestStatus.InCorso))
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.InvalidTransition, ServiceRequestErrorCodes.CannotAddPhotosMessageKey);
        }

        var current = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).ToList();
        if (current.Count + photos.Count > ServiceRequestLimits.MaxWorkPhotos)
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.PhotoLimitReached,
                ServiceRequestErrorCodes.PhotoLimitReachedMessageKey,
                ServiceRequestLimits.MaxWorkPhotos,
                current.Count,
                photos.Count);
        }

        var contentTypes = new List<string>(photos.Count);
        foreach (var photo in photos)
            contentTypes.Add(await ValidatePhotoAsync(photo, cancellationToken));

        var stored = new List<ServiceRequestPhoto>(photos.Count);
        try
        {
            for (var index = 0; index < photos.Count; index++)
            {
                var key = StorageKeys.ServiceRequestPhoto(request.Id, StorageKeys.NewFileName(photos[index].FileName));
                await using var content = photos[index].OpenReadStream();
                await fileStorage.PutAsync(StorageBucket.Private, key, content, contentTypes[index], cancellationToken);
                stored.Add(new ServiceRequestPhoto(Guid.NewGuid(), key, Now(), phase));
            }

            // Saved under the xmin check: two uploads at once never overwrite each other's list (the second gets 409 and retries).
            request.WorkPhotosJson = ServiceRequestJson.Serialize(current.Concat(stored));
            request.UpdatedAt = Now();
            await SaveAsync(request, "work photos", cancellationToken);
        }
        catch
        {
            await RemoveObjectsAsync(stored);
            throw;
        }

        logger.LogInformation("ServiceRequest {Id}: {Count} work photo(s) added ({Phase})", request.Id, stored.Count, phase);
        return request;
    }

    public async Task<ServiceRequest> MarkChecklistItemAsync(
        Guid id,
        Guid supplierOrgId,
        string itemId,
        bool done,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        var request = await GetRequestForActiveSupplierOrThrow(id, supplierOrgId, cancellationToken);

        if (request.Status is not (ServiceRequestStatus.PresoInCarico or ServiceRequestStatus.InCorso))
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.InvalidTransition, ServiceRequestErrorCodes.CannotCompleteMessageKey);
        }

        request.ChecklistJson = WorkChecklist.Mark(request.ChecklistJson, itemId.Trim(), done, Now());
        request.UpdatedAt = Now();
        await SaveAsync(request, "checklist", cancellationToken);
        return request;
    }

    // The to-do list is fixed when the supplier takes or starts the job with the flag on, so the rules of a job never change while it is under way.
    private void FixWorkChecklist(ServiceRequest request)
    {
        if (ServiceRequestJson.ReadChecklist(request.ChecklistJson).Count > 0 || featureFlags?.IsEnabled(FeatureFlags.ServiceWorkProof) != true)
            return;

        if (WorkChecklist.FixedFor(request.Category) is { } fixedList)
            request.ChecklistJson = fixedList;
    }

    public async Task<ServiceRequestPhotoContent?> OpenWorkPhotoAsync(
        ServiceRequest request,
        Guid photoId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var photos = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Select(photo => (photo.Id, photo.Key, Name: "lavoro")).ToList();
        photos.AddRange(RequestPhotos.Read(request.RequestPhotosJson).Select(photo => (photo.Id, photo.Key, Name: "richiesta")));
        var position = photos.FindIndex(photo => photo.Id == photoId);
        if (position < 0)
            return null;

        var (_, key, name) = photos[position];
        if (!StorageKeys.IsValid(key) || !key.StartsWith($"service-requests/{request.Id}/photos/", StringComparison.Ordinal))
        {
            logger.LogWarning("ServiceRequest {Id}: work photo {PhotoId} has a storage key outside its folder", request.Id, photoId);
            return null;
        }

        var content = await fileStorage.OpenReadAsync(StorageBucket.Private, key, cancellationToken);
        if (content is null)
        {
            logger.LogWarning("ServiceRequest {Id}: the file of work photo {PhotoId} is missing from the storage", request.Id, photoId);
            return null;
        }

        return new ServiceRequestPhotoContent(content, StorageKeys.ContentTypeFor(key), $"{name}-{position + 1}{Path.GetExtension(key)}");
    }

    private async Task<string> ValidatePhotoAsync(IFormFile file, CancellationToken cancellationToken)
    {
        var name = DisplayName(file);
        if (file is null || file.Length == 0 || file.Length > ServiceRequestLimits.MaxPhotoFileSizeBytes || !images.ValidateImage(file))
            throw PhotoInvalid(name);

        await using var content = file.OpenReadStream();
        var detected = await ImageSignature.DetectAsync(content, cancellationToken);
        if (detected is null
            || !string.Equals(detected, file.ContentType, StringComparison.OrdinalIgnoreCase)
            || !ExtensionMatches(Path.GetExtension(file.FileName), detected))
        {
            throw PhotoInvalid(name);
        }

        return detected;
    }

    private static bool ExtensionMatches(string extension, string contentType) =>
        (extension.ToLowerInvariant(), contentType) switch
        {
            (".jpg" or ".jpeg", "image/jpeg") => true,
            (".png", "image/png") => true,
            (".webp", "image/webp") => true,
            _ => false,
        };

    private static DomainRuleException PhotoInvalid(string fileName) =>
        new(ServiceRequestErrorCodes.PhotoInvalid, ServiceRequestErrorCodes.PhotoInvalidMessageKey, fileName);

    private static string DisplayName(IFormFile? file)
    {
        var name = Path.GetFileName(file?.FileName ?? string.Empty);
        return name.Length > 100 ? name[..100] : name;
    }

    private Task RemoveObjectsAsync(IReadOnlyList<ServiceRequestPhoto> stored) => RemoveKeysAsync(stored.Select(photo => photo.Key));

    private async Task RemoveKeysAsync(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            try
            {
                await fileStorage.DeleteAsync(StorageBucket.Private, key);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove the work photo object {Key} of a failed upload", key);
            }
        }
    }
}
