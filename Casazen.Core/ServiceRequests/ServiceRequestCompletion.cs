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

    public static int RequiredAfterPhotos(string category, bool hasChecklist) =>
        hasChecklist ? WorkProofProfile.For(category)?.AfterPhotos ?? 0 : 0;

    public static int RequiredBeforePhotos(string category, bool hasChecklist) =>
        hasChecklist ? WorkProofProfile.For(category)?.BeforePhotos ?? 0 : 0;

    public static string? ProofKind(string category, bool hasChecklist) =>
        hasChecklist ? WorkProofProfile.For(category)?.Kind : null;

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

    // With a to-do list the host sees what was done: a box left open needs the reason in the report, and the photos the kind of
    // service asks for (the place on arrival and at the end, a delivery, a vehicle handed over) must be there, taken from the start
    // of the job, because a sentence alone cannot settle a complaint. Services given to guests ask for no photos of people.
    private static void ValidateWorkProof(ServiceRequest request, IReadOnlyList<WorkChecklistEntry> checklist, bool hasReport)
    {
        if (WorkChecklist.OpenCount(checklist) > 0 && !hasReport)
            throw new DomainRuleException(ServiceRequestErrorCodes.ChecklistOpen, ServiceRequestErrorCodes.ChecklistOpenMessageKey);

        var photos = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson)
            .Where(photo => photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.Key))
            .ToList();

        // Photos are accepted only once the job is taken, so a photo of the arrival counts even if taken before pressing start;
        // photos of the result count only from the start, so the arrival cannot be passed off as the end.
        var requiredBefore = RequiredBeforePhotos(request.Category, hasChecklist: true);
        var beforePhotos = photos.Count(photo => photo.Phase == WorkPhotoPhase.Before);
        if (beforePhotos < requiredBefore)
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.BeforePhotosRequired, ServiceRequestErrorCodes.BeforePhotosRequiredMessageKey, requiredBefore, beforePhotos);
        }

        var requiredAfter = RequiredAfterPhotos(request.Category, hasChecklist: true);
        var since = request.StartedAt ?? request.ScheduledStartUtc;
        var afterPhotos = photos.Count(photo => photo.Phase == WorkPhotoPhase.After && (since is null || photo.UploadedAt >= since));
        if (afterPhotos < requiredAfter)
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.AfterPhotosRequired, ServiceRequestErrorCodes.AfterPhotosRequiredMessageKey, requiredAfter, afterPhotos);
        }
    }
}
