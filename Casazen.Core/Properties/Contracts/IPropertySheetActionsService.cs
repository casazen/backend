using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.GuestPortal;

namespace Casazen.Core.Properties.Contracts;

public interface IPropertySheetActionsService
{
    Task<Property> ArchiveAsync(Guid propertyId, CancellationToken cancellationToken = default);

    Task<Property> UnarchiveAsync(Guid propertyId, CancellationToken cancellationToken = default);

    Task<GuestHostExtra?> FindLateArrivalSupplementAsync(Property property, CancellationToken cancellationToken = default);

    Task<TimeOnly?> FindAgencyLateArrivalAsync(Property property, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Property>> ListForExportAsync(HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default);

    Task EnsureLateArrivalSupplementAsync(Property property, Guid extraId, CancellationToken cancellationToken = default);
}

public static class PropertyArchiveErrorCodes
{
    public const string HasUpcomingBookings = "property_archive_has_upcoming_bookings";

    public const string HasActiveLeases = "property_archive_has_active_leases";
}
