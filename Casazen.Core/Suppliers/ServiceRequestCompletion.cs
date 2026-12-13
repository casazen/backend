using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;

namespace Casazen.Core.Suppliers;

public static class ServiceRequestCompletion
{
    // For work with a visible result, an authenticated work photo can stand in for the report.
    // Excursions, check-ins and other activities require a report, without asking for guest photos.
    public static bool AllowsPhotoInsteadOfReport(string category) =>
        category is ServiceCategories.Cleaning or ServiceCategories.Gardening
            or ServiceCategories.Maintenance or ServiceCategories.Plumbing or ServiceCategories.Electrical;

    public static void Validate(ServiceRequest request, string? notes, DateTime nowUtc)
    {
        if (request.ScheduledStartUtc > nowUtc || request.ScheduledEndUtc > nowUtc)
            throw new DomainRuleException("service_request_too_early", ServiceRequestErrorCodes.TooEarlyMessageKey);

        if (notes?.Count(char.IsLetterOrDigit) >= 10)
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
}
