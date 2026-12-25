using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Cleaning.Services;

public sealed class HouseNoticeSender(AppDbContext db, IMessageReplyService messages) : IHouseNoticeSender
{
    public async Task<bool> CanReachAsync(HostScope scope, Guid bookingId, CancellationToken cancellationToken = default) =>
        (await messages.ChooseChannelAsync(scope, bookingId, cancellationToken)).Channel != MessageContactChannel.None;

    public async Task SendAsync(HostScope scope, Guid bookingId, HouseNotice notice, TimeOnly time, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var text = CleaningTexts.HouseNotice(notice, time.ToString("HH:mm", CultureInfo.InvariantCulture), await LanguageAsync(scope.OrgId, bookingId, cancellationToken));
        await messages.StartConversationAsync(scope, bookingId, text, key, userId: null, MessageOrigin.Automation, cancellationToken);
    }

    // The language the guest chose at check-in, then the one of its country: the notice exists in Italian and English, and English is for everybody else.
    private async Task<string> LanguageAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var chosen = await db.GuestCheckInSessions.AsNoTracking()
            .Where(session => session.OrgId == orgId && session.BookingId == bookingId && session.Language != null)
            .OrderByDescending(session => session.ExpiresAt)
            .Select(session => session.Language)
            .FirstOrDefaultAsync(ct);
        var country = await db.Bookings.AsNoTracking()
            .Where(booking => booking.OrgId == orgId && booking.Id == bookingId)
            .Select(booking => booking.Guest.Country)
            .FirstOrDefaultAsync(ct);
        return (GuestLanguages.Normalize(chosen) ?? GuestLanguages.OfCountry(country) ?? GuestLanguages.Default) == GuestLanguages.Default ? GuestLanguages.Default : "en";
    }
}
