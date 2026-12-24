using Casazen.Core.Entities.Enums;

namespace Casazen.Core.ServiceRequests;

public static class InterventionRatingRules
{
    public const int Min = 1;

    public const int Max = 5;

    // A vote speaks about work that was done: a refused or cancelled request says nothing about it.
    public static bool CanRate(ServiceRequestStatus status) =>
        status is ServiceRequestStatus.Completato or ServiceRequestStatus.Pagato;
}
