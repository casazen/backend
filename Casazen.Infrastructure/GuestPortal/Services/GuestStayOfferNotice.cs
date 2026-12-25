using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.GuestPortal.Services;

/// <summary>Tells a guest about the offer: by e-mail with the link of the portal, and in the conversation when the guest wrote there.</summary>
public sealed class GuestStayOfferNotice(
    AppDbContext db,
    IFeatureFlags featureFlags,
    PublicSiteLinks siteLinks,
    IGuestStayLinkProvider links,
    IGuestMessageService messages,
    IEmailQueue emailQueue,
    TimeProvider clock,
    ILogger<GuestStayOfferNotice> logger,
    IGuestEmailBrandingProvider? emailBranding = null,
    IGuestEmailLanguageProvider? emailLanguage = null)
{
    public async Task<bool> CanReachAsync(Booking booking, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(booking);
        return featureFlags.IsEnabled(FeatureFlags.GuestPortal) && siteLinks.IsConfigured && await GuestAsync(booking, ct) is not null;
    }

    public async Task SendAsync(Booking booking, GuestStayOffer offer, string timeZone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(offer);

        var culture = await emailLanguage.CultureOrAsync(booking.OrgId, booking.Id, EmailTemplates.DefaultCulture, cancellationToken: ct);
        var mailed = await MailAsync(booking, offer, timeZone, culture, ct);

        // The offer answers a guest who wrote. Who never did finds it in the e-mail and in the portal: a conversation is not opened for it.
        var conversation = db.GuestThreads.Where(thread => thread.OrgId == booking.OrgId && thread.BookingId == booking.Id);
        if (!await conversation.AnyAsync(ct))
            return;

        if (mailed)
        {
            // This e-mail already says there is something to read: the usual one about a new answer would be the second in a minute.
            var now = clock.GetUtcNow().UtcDateTime;
            await conversation.ExecuteUpdateAsync(set => set.SetProperty(thread => thread.GuestNotifiedAt, now), ct);
        }

        await messages.ReplyAsAssistantAsync(booking.Id, GuestStayTexts.Offer(offer, timeZone, culture), $"stay-offer-{offer.Id:N}", userId: null, ct);
    }

    private async Task<bool> MailAsync(Booking booking, GuestStayOffer offer, string timeZone, CultureInfo culture, CancellationToken ct)
    {
        if (await GuestAsync(booking, ct) is not { } guest || await links.UrlAsync(booking.OrgId, booking.Id, ct) is not { } url)
            return false;

        var branding = await emailBranding.ForOrgOrNullAsync(booking.OrgId, ct);
        var content = EmailTemplates.GuestStayOffer(culture, guest.FirstName, guest.PropertyName, offer.Terms, timeZone, url, branding);
        if (emailQueue.Enqueue(guest.Email, content, EmailTemplates.Names.GuestStayOffer))
            return true;

        logger.LogWarning("The e-mail of offer {OfferId} for booking {BookingId} of org {OrgId} was not queued: the guest finds it in the portal", offer.Id, booking.Id, booking.OrgId);
        return false;
    }

    private async Task<Recipient?> GuestAsync(Booking booking, CancellationToken ct) =>
        await db.Bookings.AsNoTracking()
            .Where(b => b.Id == booking.Id && b.OrgId == booking.OrgId && b.Guest.DataAnonymizedDate == null && b.Guest.Email != string.Empty)
            .Select(b => new Recipient(b.Guest.FirstName, b.Guest.Email, b.Property.Name))
            .FirstOrDefaultAsync(ct);

    private sealed record Recipient(string FirstName, string Email, string PropertyName);
}
