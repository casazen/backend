using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Suppliers;

namespace Casazen.Core.ServiceRequests;

/// <summary>What a supplier left of a finished job: how many photos, the points of the list, the hour. Never what the photos show.</summary>
public sealed record SupplierWorkProof(int NeededPhotos, int MissingPhotos, int Photos, int DonePoints, int Points, bool HasReport, bool HasSchedule, TimeSpan Late)
{
    public bool IsLate => Late > CleaningCaseRules.LateAfter;

    /// <summary>Neither a photo nor a word: there is nothing to look at before paying.</summary>
    public bool IsEmpty => Photos == 0 && !HasReport;

    public bool IsInOrder => MissingPhotos == 0 && DonePoints == Points && !IsLate && !IsEmpty;

    public static SupplierWorkProof Of(ServiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var left = CleaningProof.Of(request);
        // A cleaning is seen: one photo at least. The other jobs may close with a report alone, as the platform asks them.
        var after = request.Category == ServiceCategories.Cleaning ? left.NeededAfter : left.RequiredAfter;
        return new SupplierWorkProof(
            left.RequiredBefore + after,
            Math.Max(0, left.RequiredBefore - left.PhotosBefore) + Math.Max(0, after - left.PhotosAfter),
            left.PhotosBefore + left.PhotosAfter,
            left.ChecklistDone,
            left.ChecklistTotal,
            left.HasReport,
            request is { ScheduledEndUtc: not null, CompletedAt: not null },
            request.ScheduledEndUtc is { } due && EndOf(request) is { } ended && ended > due ? ended - due : TimeSpan.Zero);
    }

    // The platform takes the end of a job only after its hour, often in the evening: the last photo of the result says better when the work was over.
    private static DateTime? EndOf(ServiceRequest request)
    {
        var photos = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Where(photo => photo.Phase == WorkPhotoPhase.After).Select(photo => photo.UploadedAt).ToList();
        return photos.Count > 0 && request.CompletedAt is { } closed && photos.Max() < closed ? photos.Max() : request.CompletedAt;
    }
}
