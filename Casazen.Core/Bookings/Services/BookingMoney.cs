using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Bookings.Services;

public enum BookingMoneyCollector
{
    Host,
    Channel,
    Unknown,
}

public enum BookingMoneyLineKind
{
    Stay,
    Cleaning,
    TouristTax,
    Extra,
}

public enum BookingMoneyPayer
{
    Guest,
    Channel,
}

public enum BookingPayoutSource
{
    Channel,
    Stripe,
    Host,
}

public sealed record BookingMoneyPayment(PaymentStatus Status, decimal Amount, decimal RefundedAmount, DateTime? ProcessedAt, bool ThroughStripe);

public sealed record BookingMoneyFacts(
    decimal Total,
    decimal Stay,
    decimal Cleaning,
    decimal TouristTax,
    string Currency,
    bool ChannelBooking,
    bool? ChannelCollects,
    decimal? ChannelCommission,
    DateOnly Arrival,
    string Timezone,
    IReadOnlyList<BookingMoneyPayment> Payments);

public sealed record BookingMoneyLine(BookingMoneyLineKind Kind, decimal Amount, BookingMoneyPayer Payer, BookingLineFiscal? Fiscal = null);

public sealed record BookingPayout(decimal Amount, DateOnly? ExpectedOn, BookingPayoutSource Source);

public sealed record BookingMoneySummary(
    string Currency,
    decimal Total,
    decimal Collected,
    decimal ToCollect,
    decimal ToCollectFromGuest,
    decimal ToCollectFromChannel,
    BookingMoneyCollector Collector,
    decimal? ChannelCommission,
    BookingPayout? ExpectedPayout,
    IReadOnlyList<BookingMoneyLine> Lines);

public static class BookingMoney
{
    public static BookingMoneyFacts FactsOf(Booking booking)
    {
        ArgumentNullException.ThrowIfNull(booking);
        return new BookingMoneyFacts(
            booking.TotalPrice,
            booking.BasePrice,
            booking.CleaningFee,
            booking.TouristTax,
            StayCurrency.ForProperty(booking.Property),
            OtaChannelActionPolicy.IsChannelBooking(booking),
            booking.OtaCompanyCollect,
            booking.OtaCommission,
            DateOnly.FromDateTime(booking.CheckInDate),
            booking.Property.Timezone,
            booking.Payments
                .Select(p => new BookingMoneyPayment(p.Status, p.Amount, p.RefundedAmount, p.ProcessedAt, p.StripePaymentIntentId != null))
                .ToList());
    }

    // What the host still has to collect from the guest, as the booking's money panel says it; a cancelled booking has nothing left to collect.
    public static decimal ToCollectFromGuest(Booking booking, IEnumerable<BookingPaymentFact> payments)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(payments);
        if (booking.Status == BookingStatus.Cancelled)
            return 0m;

        var facts = FactsOf(booking) with
        {
            Payments = payments.Select(p => new BookingMoneyPayment(p.Status, p.Amount, p.RefundedAmount, null, false)).ToList(),
        };
        return Summarize(facts).ToCollectFromGuest;
    }

    public static BookingMoneySummary Summarize(BookingMoneyFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var collected = BookingListRules.PaidAmount(facts.Payments.Select(p => new BookingPaymentFact(p.Status, p.Amount, p.RefundedAmount)));
        var toCollect = Math.Max(0m, facts.Total - collected);
        var collector = !facts.ChannelBooking
            ? BookingMoneyCollector.Host
            : facts.ChannelCollects switch
            {
                true => BookingMoneyCollector.Channel,
                false => BookingMoneyCollector.Host,
                null => BookingMoneyCollector.Unknown,
            };
        var channelPays = collector == BookingMoneyCollector.Channel;
        var payer = channelPays ? BookingMoneyPayer.Channel : BookingMoneyPayer.Guest;

        var lines = new List<BookingMoneyLine> { new(BookingMoneyLineKind.Stay, facts.Stay, payer) };
        if (facts.Cleaning != 0m)
            lines.Add(new(BookingMoneyLineKind.Cleaning, facts.Cleaning, payer));
        // The tourist tax is the guest's to pay at the property unless the channel says it collected it with the stay.
        if (facts.TouristTax != 0m)
            lines.Add(new(BookingMoneyLineKind.TouristTax, facts.TouristTax, payer));
        var extra = facts.Total - facts.Stay - facts.Cleaning - facts.TouristTax;
        if (extra > 0m)
            lines.Add(new(BookingMoneyLineKind.Extra, extra, payer));

        return new BookingMoneySummary(
            facts.Currency,
            facts.Total,
            collected,
            toCollect,
            channelPays ? 0m : toCollect,
            channelPays ? toCollect : 0m,
            collector,
            facts.ChannelBooking ? facts.ChannelCommission : null,
            PayoutOf(facts, collector, collected),
            lines);
    }

    private static BookingPayout? PayoutOf(BookingMoneyFacts facts, BookingMoneyCollector collector, decimal collected)
    {
        if (collector == BookingMoneyCollector.Channel)
        {
            // The portals pay out the day after the arrival, in the property's own calendar.
            return new BookingPayout(facts.Total - (facts.ChannelCommission ?? 0m), facts.Arrival.AddDays(1), BookingPayoutSource.Channel);
        }

        if (collected <= 0m)
            return null;

        var lastStripe = facts.Payments
            .Where(p => p.ThroughStripe && p.ProcessedAt is not null && p.Status is PaymentStatus.Completed or PaymentStatus.PartiallyRefunded)
            .Max(p => p.ProcessedAt);
        return lastStripe is { } at
            ? new BookingPayout(collected, DateOnly.FromDateTime(Utilities.TimezoneHelper.ConvertUtcToLocal(at, facts.Timezone)), BookingPayoutSource.Stripe)
            : new BookingPayout(collected, null, BookingPayoutSource.Host);
    }
}
