using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed class OnSiteCardGuarantee(
    AppDbContext db, IStripeService stripe, OnSiteRequestNotifier notifier, IConfiguration configuration, TimeProvider clock)
{
    internal const string Kind = "direct-booking-onsite-guarantee";
    internal const string Description = "Direct checkout - payment on site";
    internal sealed record Verified(Guid BookingId, string EmailToken);

    internal static bool IsGuaranteed(Booking booking) =>
        booking.Source == BookingSource.Direct && booking.PaymentOption == PaymentOption.OnSite
        && !string.IsNullOrEmpty(booking.StripeSetupIntentId) && !string.IsNullOrEmpty(booking.StripePaymentMethodId);

    // Each direct checkout has a dedicated Stripe customer. Release its card after cancellation is committed.
    internal static async Task ReleaseAsync(Booking booking, IStripeService stripe, ILogger logger, CancellationToken ct)
    {
        if (!IsGuaranteed(booking) || booking.Status != BookingStatus.Cancelled) return;
        var account = booking.Payments.FirstOrDefault(p => p.StripeAccountId != null)?.StripeAccountId;
        if (string.IsNullOrEmpty(account)) return;
        try
        {
            await stripe.DetachPaymentMethodAsync(booking.StripePaymentMethodId!, account, ct);
        }
        catch (Stripe.StripeException ex)
        {
            logger.LogWarning("Could not release the guarantee of cancelled booking {BookingId} ({Code})", booking.Id, ex.StripeError?.Code);
        }
    }

    internal static bool Covers(Stripe.SetupIntent setup, Booking booking, decimal amount)
    {
        var metadata = setup.Metadata;
        return setup.Id == booking.StripeSetupIntentId && setup.Status == "succeeded" && setup.Usage == "off_session"
            && !string.IsNullOrEmpty(booking.StripeCustomerId) && setup.CustomerId == booking.StripeCustomerId
            && setup.PaymentMethod is { Type: "card", Card: not null } card && !string.IsNullOrEmpty(card.Id)
            && card.CustomerId == booking.StripeCustomerId
            && metadata?.GetValueOrDefault("kind") == Kind
            && metadata.GetValueOrDefault("bookingId") == booking.Id.ToString()
            && metadata.GetValueOrDefault("orgId") == booking.OrgId.ToString()
            && metadata.GetValueOrDefault("consent") == "onsite-balance-v1"
            && metadata.GetValueOrDefault("currency") == StayCurrency.ForProperty(booking.Property)
            && long.TryParse(metadata.GetValueOrDefault("amount"), out var limit) && amount > 0 && amount * 100m <= limit;
    }

    internal async Task<Verified?> VerifyAsync(Stripe.SetupIntent delivered, string? account)
    {
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(delivered.PaymentMethodId)
            || !Guid.TryParse(delivered.Metadata?.GetValueOrDefault("bookingId"), out var id))
            return null;

        // Different Stripe event IDs can refer to the same setup. Serialize with expiry and host approval.
        if (db.Database.IsNpgsql())
            await db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Bookings" WHERE "Id" = {id} FOR UPDATE""").ToListAsync();
        var booking = await db.Bookings.Include(b => b.Property).Include(b => b.Payments).SingleOrDefaultAsync(b => b.Id == id);
        if (booking == null || !OnSiteRequests.IsOpenRequest(booking) || !OnSiteRequests.AwaitingCard(booking)
            || booking.StripeSetupIntentId != delivered.Id || booking.StripeCustomerId != delivered.CustomerId
            || booking.GuestEmailVerificationTokenHash != null || booking.RequestExpiresAt is not { } expires
            || expires < clock.GetUtcNow().UtcDateTime
            || !booking.Payments.Any(p => p.OrgId == booking.OrgId && p.StripeAccountId == account
                && p.Method == PaymentMethod.CashOnArrival && p.Status == PaymentStatus.Pending))
            return null;

        var setup = await stripe.GetSetupIntentAsync(delivered.Id, account);
        if (!Covers(setup, booking, booking.TotalPrice) || setup.PaymentMethod.Id != delivered.PaymentMethodId)
            return null;

        var token = OnSiteRequests.NewEmailVerificationToken();
        booking.StripePaymentMethodId = setup.PaymentMethod.Id;
        booking.GuestEmailVerificationTokenHash = OnSiteRequests.HashEmailVerificationToken(token);
        booking.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        booking.RequestExpiresAt = booking.UpdatedAt.AddMinutes(OnSiteRequests.GetEmailVerificationMinutes(configuration));
        await db.SaveChangesAsync();
        return new Verified(id, token);
    }

    internal Task NotifyAsync(Verified card) => notifier.RequestReceivedAsync(card.BookingId, card.EmailToken);
}
