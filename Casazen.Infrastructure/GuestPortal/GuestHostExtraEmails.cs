using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.GuestPortal;

public enum GuestHostExtraEmail { Approved, PaymentReminder, Declined, Lapsed, Confirmed, Withdrawn, NotConfirmed, Charge }

public sealed class GuestHostExtraEmails(
    AppDbContext db,
    IGuestPortalLinkService links,
    IEmailQueue emailQueue,
    ILogger<GuestHostExtraEmails> logger,
    IGuestEmailBrandingProvider? emailBranding = null,
    IGuestEmailLanguageProvider? emailLanguage = null)
{
    public async Task<bool> SendAsync(GuestHostExtraOrder order, GuestHostExtraEmail email, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        try
        {
            return await TrySendAsync(order, email, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The order has already changed state; a lost e-mail must not undo it. The guest still sees the state in the portal.
            logger.LogError(ex, "The {Email} e-mail of extra order {OrderId} of org {OrgId} was not queued", email, order.Id, order.OrgId);
            return false;
        }
    }

    private async Task<bool> TrySendAsync(GuestHostExtraOrder order, GuestHostExtraEmail email, CancellationToken cancellationToken)
    {
        var guest = await db.Bookings.AsNoTracking()
            .Where(b => b.Id == order.BookingId && b.OrgId == order.OrgId)
            .Select(b => new
            {
                b.Guest.FirstName,
                b.Guest.Email,
                b.Guest.DataAnonymizedDate,
                b.BookingCode,
                PropertyName = b.Property.Name,
                b.Property.PhotoUrls,
                b.Org.HeroImageUrl,
                HostName = b.Org.DisplayName ?? b.Org.Name
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (guest is null || !FiscalDocumentDeliveryService.TryUseAddress(guest.Email, guest.DataAnonymizedDate, out var address))
        {
            logger.LogInformation("The {Email} e-mail of extra order {OrderId} of org {OrgId} was not queued: the guest has no address to write to", email, order.Id, order.OrgId);
            return false;
        }

        var made = await links.GetOrCreateAsync(order.OrgId, order.BookingId, null, cancellationToken);
        if (made is null)
            return false;

        var url = $"{links.BuildUrl(made.Link)}?page=extras";
        var culture = await emailLanguage.CultureOrAsync(order.OrgId, order.BookingId, EmailTemplates.DefaultCulture, cancellationToken: cancellationToken);
        var branding = await emailBranding.ForOrgOrNullAsync(order.OrgId, cancellationToken);
        var cents = (int)Math.Round(order.Amount * 100m, MidpointRounding.AwayFromZero);
        var due = order.PaymentDueAt ?? DateTime.UtcNow;
        var remindersLeft = email == GuestHostExtraEmail.Approved && order.ApprovedAt is { } approved
            ? 2 - GuestExtraPaymentDeadline.RemindersCoveredByApproval(approved, due)
            : 2 - order.PaymentRemindersSent;
        var details = new GuestExtraPaymentDetails(GuestPortalOverviewService.Photos(guest.PhotoUrls, guest.HeroImageUrl).FirstOrDefault(),
            branding?.Name ?? guest.HostName, order.Quantity, BookingCodes.Format(guest.BookingCode), guest.PropertyName, Math.Max(0, remindersLeft));

        var (content, name) = email switch
        {
            GuestHostExtraEmail.Approved => (EmailTemplates.GuestExtraApproved(culture, guest.FirstName, order.Name, cents, order.Currency, due, url, branding, details),
                EmailTemplates.Names.GuestExtraApproved),
            GuestHostExtraEmail.Charge => (EmailTemplates.GuestCharge(culture, guest.FirstName, order.Name, cents, order.Currency, url, branding, details with { RemindersLeft = 0 }),
                EmailTemplates.Names.GuestCharge),
            GuestHostExtraEmail.PaymentReminder => (EmailTemplates.GuestExtraPaymentReminder(culture, guest.FirstName, order.Name, cents, order.Currency, due, url, branding, details),
                EmailTemplates.Names.GuestExtraPaymentReminder),
            GuestHostExtraEmail.Declined => (EmailTemplates.GuestExtraDeclined(culture, guest.FirstName, order.Name, url, branding, order.DeclineReason, order.DeclineMessage),
                EmailTemplates.Names.GuestExtraDeclined),
            GuestHostExtraEmail.Withdrawn => (EmailTemplates.GuestExtraWithdrawn(culture, guest.FirstName, order.Name, url, branding), EmailTemplates.Names.GuestExtraWithdrawn),
            GuestHostExtraEmail.NotConfirmed => (EmailTemplates.GuestExtraNotConfirmed(culture, guest.FirstName, order.Name, url, branding),
                EmailTemplates.Names.GuestExtraNotConfirmed),
            GuestHostExtraEmail.Lapsed => (EmailTemplates.GuestExtraLapsed(culture, guest.FirstName, order.Name, url, branding), EmailTemplates.Names.GuestExtraLapsed),
            _ => (EmailTemplates.GuestExtraConfirmed(culture, guest.FirstName, order.Name, cents, order.Currency, url, branding), EmailTemplates.Names.GuestExtraConfirmed),
        };

        if (!emailQueue.Enqueue(address, content, name))
        {
            logger.LogWarning("The {Email} e-mail of extra order {OrderId} of org {OrgId} was not queued: the queue did not take it", email, order.Id, order.OrgId);
            return false;
        }

        logger.LogInformation("The {Email} e-mail of extra order {OrderId} of org {OrgId} was queued for its guest", email, order.Id, order.OrgId);
        return true;
    }
}
