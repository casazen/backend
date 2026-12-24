using Casazen.Core.Cleaning;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Cleaning.Controllers;

internal sealed record BookingCleaningAccess(Guid OrgId, ActionResult? Result)
{
    // The booking is read through the tenant filter, so another org's answers like a missing one; the permission is the one of a service
    // request on the property of the booking, as on the interventions page.
    public static async Task<BookingCleaningAccess> AuthorizeAsync(
        ControllerBase controller,
        Guid bookingId,
        IHostResourceLookup hostResources,
        IAuthorizationService authorizationService,
        IOrgContextResolver orgContextResolver,
        CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return new BookingCleaningAccess(Guid.Empty, controller.Unauthorized());

        var booking = await hostResources.ForBookingAsync(bookingId, cancellationToken);
        if (booking is null || booking.OrgId != orgId.Value)
        {
            return new BookingCleaningAccess(orgId.Value, controller.ApiProblem(
                StatusCodes.Status404NotFound, BookingCleaningAssignRules.BookingNotFound, BookingCleaningAssignRules.BookingNotFoundMessageKey));
        }

        return await authorizationService.IsAuthorizedAsync(controller.User, booking, ServiceRequestOperations.Write)
            ? new BookingCleaningAccess(orgId.Value, null)
            : new BookingCleaningAccess(orgId.Value, controller.Forbid());
    }
}
