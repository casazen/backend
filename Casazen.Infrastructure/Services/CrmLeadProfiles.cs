using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// A profile made only of what anonymous forms said: no guest the host knows and no line of a list the host imported. Only such a profile takes
/// the property and the phone key of a welcome form. Anybody with the printed code of a house can type any address there, so the form must not
/// open to that house, nor tie to a number, a profile that holds the host's own data of another house.
/// </summary>
internal static class CrmLeadProfiles
{
    public static async Task<bool> IsAnonymousLeadAsync(AppDbContext db, GuestCrmProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(profile);

        var orgId = profile.OrgId;
        var profileId = profile.Id;
        if (await db.Guests.AnyAsync(guest => guest.OrgId == orgId && guest.GuestCrmProfileId == profileId, cancellationToken))
            return false;

        return !await db.GuestContacts
            .Where(CrmContactRules.IsImport)
            .AnyAsync(contact => contact.OrgId == orgId && contact.GuestCrmProfileId == profileId, cancellationToken);
    }
}
