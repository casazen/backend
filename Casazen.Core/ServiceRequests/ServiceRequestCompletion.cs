using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;

namespace Casazen.Core.Suppliers;

public static class ServiceRequestCompletion
{
    // For work with a visible result, an authenticated work photo can stand in for the report.
    // Excursions, check-ins and other activities require a report, without asking for guest photos.
    public static bool AllowsPhotoInsteadOfReport(string category) =>
        category is ServiceCategories.Cleaning or ServiceCategories.Gardening
            or ServiceCategories.Maintenance or ServiceCategories.Plumbing or ServiceCategories.Electrical;

    public const int MinAfterPhotos = 2;

    public static int RequiredAfterPhotos(string category, bool hasChecklist) =>
        hasChecklist && AllowsPhotoInsteadOfReport(category) ? MinAfterPhotos : 0;

    public static void Validate(ServiceRequest request, string? notes, DateTime nowUtc)
    {
        if (request.ScheduledStartUtc > nowUtc || request.ScheduledEndUtc > nowUtc)
            throw new DomainRuleException("service_request_too_early", ServiceRequestErrorCodes.TooEarlyMessageKey);

        var hasReport = notes?.Count(char.IsLetterOrDigit) >= 10;
        var checklist = ServiceRequestJson.ReadChecklist(request.ChecklistJson);
        if (checklist.Count > 0)
        {
            ValidateWorkProof(request, checklist, hasReport);
            return;
        }

        if (hasReport)
            return;

        if (AllowsPhotoInsteadOfReport(request.Category))
        {
            if (ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Any(photo =>
                photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.Key)
                && (request.ScheduledStartUtc is null || photo.UploadedAt >= request.ScheduledStartUtc)))
                return;

            throw new DomainRuleException("service_request_evidence_required", ServiceRequestErrorCodes.EvidenceRequiredMessageKey);
        }

        throw new DomainRuleException("service_request_report_required", ServiceRequestErrorCodes.ReportRequiredMessageKey);
    }

    // With a to-do list the host sees what was done: a box left open needs the reason in the report, and work with a visible
    // result needs photos of the end state, because a sentence alone cannot settle a complaint.
    private static void ValidateWorkProof(ServiceRequest request, IReadOnlyList<WorkChecklistEntry> checklist, bool hasReport)
    {
        if (WorkChecklist.OpenCount(checklist) > 0 && !hasReport)
            throw new DomainRuleException(ServiceRequestErrorCodes.ChecklistOpen, ServiceRequestErrorCodes.ChecklistOpenMessageKey);

        var required = RequiredAfterPhotos(request.Category, hasChecklist: true);
        var since = request.StartedAt ?? request.ScheduledStartUtc;
        var afterPhotos = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Count(photo =>
            photo.Phase == WorkPhotoPhase.After && photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.Key)
            && (since is null || photo.UploadedAt >= since));
        if (afterPhotos < required)
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.AfterPhotosRequired, ServiceRequestErrorCodes.AfterPhotosRequiredMessageKey, required, afterPhotos);
        }
    }
}
