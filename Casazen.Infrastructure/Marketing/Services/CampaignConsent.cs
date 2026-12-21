using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The one reading of «this guest agreed to marketing» that a message of a routine marked as a campaign needs (<c>isCampaign</c>, the guardrail
/// that keeps marketing out of the service messages): the guest consent flag, a CRM e-mail contact that may receive promotions
/// (<see cref="CrmReachability.MarketableEmail"/>) for the address that will receive the promotion, and no erasure or suppression. The engine
/// reads it when the routine fires and the scheduled messages read it where a message is planned and again where it is sent, so the two can
/// never disagree on who has the consent.
/// </summary>
internal static class CampaignConsent
{
    // An opt-out from a campaign (the unsubscribe link, a bounce, a GDPR request) goes to the suppression list and never clears the consent
    // flag of the guest: art. 21 GDPR and art. 130 Codice privacy make it binding on every commercial message, so it is read here too.
    internal static async Task<bool> IsGrantedAsync(AppDbContext db, Guid orgId, Guid guestId, CrmReachability reachability,
        CancellationToken cancellationToken, ICrmContactIndex? contactIndex = null)
    {
        var guest = await db.Guests
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(g => g.Id == guestId
                        && g.OrgId == orgId
                        && g.MarketingConsent
                        && !g.IsDeleted
                        && !g.ErasureRequested
                        && g.DataAnonymizedDate == null)
            .Select(g => new { g.Email, g.GuestCrmProfileId })
            .FirstOrDefaultAsync(cancellationToken);
        if (guest is null)
            return false;

        if (contactIndex?.IsConfigured != true || !CrmNormalizer.TryNormalizeEmail(guest.Email, out var address))
            return false;

        var addressHash = contactIndex.Hash(address);
        var contacts = await db.GuestContacts
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(c => c.OrgId == orgId
                        && c.Channel == GuestContactChannel.Email
                        && (c.GuestId == guestId || (guest.GuestCrmProfileId != null && c.GuestCrmProfileId == guest.GuestCrmProfileId)))
            .Select(c => new { c.ValueHash, c.IsSuppressed })
            .ToListAsync(cancellationToken);
        if (contacts.Any(c => c.IsSuppressed))
            return false;

        var confirmedAddress = await db.GuestContacts
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(c => c.OrgId == orgId
                        && c.ValueHash == addressHash
                        && (c.GuestId == guestId || (guest.GuestCrmProfileId != null && c.GuestCrmProfileId == guest.GuestCrmProfileId)))
            .Where(reachability.MarketableEmail)
            .AnyAsync(cancellationToken);
        if (!confirmedAddress)
            return false;

        var hashes = contacts.Select(c => c.ValueHash).Where(h => h.Length > 0).ToList();
        hashes.Add(SuppressionService.LegacyEmailHash(address));
        hashes.Add(addressHash);

        return !await db.SuppressionListEntries
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .AnyAsync(e => e.OrgId == orgId && hashes.Contains(e.EmailHash), cancellationToken);
    }
}
