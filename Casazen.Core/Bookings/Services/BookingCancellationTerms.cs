using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Bookings.Services;

public enum BookingRefundStatus
{
    FullRefund,
    PartialRefund,
    NoRefund,
}

public sealed record BookingCancellationTerms(
    string Slug,
    string Name,
    bool Customized,
    BookingRefundStatus Status,
    DateOnly? FullRefundUntil,
    decimal? PartialRefundPercent,
    DateOnly? PartialRefundUntil,
    DateOnly? NoRefundFrom,
    bool ChannelTermsApply)
{
    // The same windows the guest area and the checkout show, so the date on the booking is never a day longer than the promise.
    public static BookingCancellationTerms? Of(
        CancellationPolicy? catalog, CancellationPolicy? effective, DateTime checkInDate, DateOnly today, bool channelBooking)
    {
        if (catalog is null || effective is null)
            return null;

        var windows = CancellationRefundPolicy.RefundWindows(effective, checkInDate);
        var status = windows.FullRefundUntil is { } full && today <= full
            ? BookingRefundStatus.FullRefund
            : windows.PartialRefundUntil is { } partial && today <= partial
                ? BookingRefundStatus.PartialRefund
                : BookingRefundStatus.NoRefund;
        var lastRefundDay = windows.PartialRefundUntil ?? windows.FullRefundUntil;

        return new BookingCancellationTerms(
            catalog.Slug,
            catalog.Name,
            !CancellationRefundPolicy.IsCatalogPolicy(catalog, effective),
            status,
            windows.FullRefundUntil,
            windows.PartialRefundPercent,
            windows.PartialRefundUntil,
            lastRefundDay?.AddDays(1),
            // A channel sells the stay under its own terms; CasaZen only knows the policy of the property it sends.
            channelBooking);
    }
}
