using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

// A promotional message of a routine goes only by e-mail, to an address the guest owns: the e-mail carries the sender block and the opt-out
// (art. 8 D.Lgs. 70/2003, art. 130 Codice privacy), a chat does not. A booking from a portal gives at most the portal's relay address, which is
// never written to for marketing, so the route does not depend on the state of any chat.
internal static class CommercialEmailRoute
{
    private const int DefaultMonthlyEmailLimit = 2;

    internal static async Task<string?> RefusalAsync(
        AppDbContext db, Guid orgId, Guid bookingId, IReadOnlyCollection<string>? relayDomains, CancellationToken ct)
    {
        if (await IsOffAsync(db, orgId, ct))
            return MessagePurposeRules.CampaignEmailOffCode;

        return await AddressAsync(db, orgId, bookingId, relayDomains, ct) is null ? MessagePurposeRules.CampaignNeedsEmailCode : null;
    }

    internal static async Task<string?> AddressAsync(
        AppDbContext db, Guid orgId, Guid bookingId, IReadOnlyCollection<string>? relayDomains, CancellationToken ct)
    {
        var booking = await db.Bookings
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(b => b.OrgId == orgId && b.Id == bookingId)
            .Select(b => new { b.Source, Email = b.Guest.DataAnonymizedDate == null && !b.Guest.IsDeleted ? b.Guest.Email : null })
            .FirstOrDefaultAsync(ct);
        return booking is null ? null : AddressOf(booking.Source, booking.Email, relayDomains);
    }

    internal static string? AddressOf(BookingSource source, string? email, IReadOnlyCollection<string>? relayDomains)
    {
        if (OtaForwardAddress.IsOtaSource(source) || MessageReplyService.UsableAddress(email) is not { } address)
            return null;

        return ReservedEmailDomains.IsNeverDeliveredAddress(address) || OtaForwardAddress.IsOnRelayDomain(address, relayDomains) ? null : address;
    }

    // «Nessuna» in the marketing settings stops every promotional e-mail, those of the routines too, although only campaigns count toward the
    // monthly cap.
    internal static async Task<bool> IsOffAsync(AppDbContext db, Guid orgId, CancellationToken ct) =>
        (await db.Set<MarketingStudioSettings>()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(s => s.OrgId == orgId)
            .Select(s => (int?)s.MonthlyEmailLimit)
            .SingleOrDefaultAsync(ct) ?? DefaultMonthlyEmailLimit) <= 0;
}
