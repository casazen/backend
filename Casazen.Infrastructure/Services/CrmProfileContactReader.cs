using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The contacts of the CRM profiles as the host screens may show them: the detail of a profile, the list, the search, the filter «reachable by
/// e-mail», the summary of a merge proposal and the actions on one contact read them here, so they all show the same contacts.
/// <list type="bullet">
/// <item>A contact given by a guest that is erased is not shown, and an erased guest opens no contact to a caller who reaches its stays: an
/// erasure that keeps a contact another guest gave too must not bring back, through the CRM, what the erased guest asked to be forgotten.</item>
/// <item>A caller limited to some properties sees a contact only when it was given at a stay it reaches (by a guest with a booking there) or at a
/// property it reaches (its welcome page, a list imported for it), as <see cref="GuestContactSource"/> records. A profile groups the guest
/// records of many bookings, at many houses: reaching one stay must not open the address the person left at another house. A contact with no
/// such source (a manual entry, a legacy welcome lead) is for the callers who reach the whole org.</item>
/// </list>
/// </summary>
internal static class CrmProfileContactReader
{
    public static IQueryable<GuestContact> VisibleTo(AppDbContext db, HostScope scope)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(scope);

        var orgId = scope.OrgId;
        var erased = Erased(db, orgId);
        var visible = db.GuestContacts.Where(contact => contact.OrgId == orgId && !erased.Any(guest => guest.Id == contact.GuestId));
        if (scope.IsOrgWide)
            return visible;

        var stays = db.Bookings.Where(booking => booking.OrgId == orgId).InScope(scope);
        var reachable = db.Properties.Where(property => property.OrgId == orgId).InScope(scope).Select(property => property.Id);
        return visible.Where(contact => db.GuestContactSources.Any(source => source.OrgId == orgId
            && source.GuestContactId == contact.Id
            && ((source.GuestId != null
                    && !erased.Any(guest => guest.Id == source.GuestId)
                    && stays.Any(booking => booking.GuestId == source.GuestId))
                || (source.PropertyId != null && reachable.Contains(source.PropertyId.Value)))));
    }

    public static async Task<List<GuestContact>> LoadAsync(
        AppDbContext db,
        HostScope scope,
        List<Guid> profileIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(profileIds);

        return await VisibleTo(db, scope)
            .AsNoTracking()
            .Where(contact => contact.GuestCrmProfileId != null && profileIds.Contains(contact.GuestCrmProfileId.Value))
            .ToListAsync(cancellationToken);
    }

    private static IQueryable<Guest> Erased(AppDbContext db, Guid orgId) =>
        db.Guests.Where(guest => guest.OrgId == orgId && (guest.DataAnonymizedDate != null || guest.IsDeleted || guest.ErasureRequested));
}
