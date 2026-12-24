using Casazen.Core.Entities;
using Casazen.Core.GuestPortal;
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

public sealed record BookingMoneyPayment(PaymentStatus Status, decimal Amount, decimal RefundedAmount, DateTime? ProcessedAt, bool ThroughStripe)
{
    // What Stripe kept, only when it is in the currency of the booking.
    public decimal? ProviderFee { get; init; }
}

// InPrice: chosen at the direct checkout and paid with the stay, so its amount is already in the total of the booking.
public sealed record BookingMoneyCharge(
    Guid Id,
    string Name,
    decimal Amount,
    bool InPrice,
    bool Settled,
    bool AddedByHost = false,
    DateTime? SettledAt = null,
    BookingChargeSettlement? SettledWith = null,
    TimeOnly? AgreedTime = null,
    GuestHostExtraCalendar? AgreedCalendar = null)
{
    public DateOnly? CreditedOn { get; init; }
}

public enum BookingChargeSettlement
{
    Card,
    Cash,
    BankTransfer,
}

public sealed record BookingMoneyTax(
    TouristTaxCollector? Collector,
    decimal? AmountDue,
    decimal Collected,
    bool PaidAtProperty,
    DateTime? CollectedAt,
    int TaxedGuests,
    int ExemptGuests,
    int Nights,
    decimal? RatePerNight);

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
    IReadOnlyList<BookingMoneyPayment> Payments)
{
    public int Nights { get; init; }

    public decimal? ChannelNet { get; init; }

    public IReadOnlyList<BookingMoneyCharge> Charges { get; init; } = [];

    public BookingMoneyTax? Tax { get; init; }
}

public sealed record BookingMoneyLine(BookingMoneyLineKind Kind, decimal Amount, BookingMoneyPayer Payer, BookingLineFiscal? Fiscal = null)
{
    public BookingMoneyCharge? Charge { get; init; }

    public BookingMoneyTax? Tax { get; init; }

    public int? Nights { get; init; }

    public decimal? PricePerNight { get; init; }

    // Null when the line is paid with the booking as a whole; otherwise whether the guest already paid this line on its own.
    public bool? Settled { get; init; }
}

public sealed record BookingCardCost(decimal Base, decimal Fee, decimal Net);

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
    IReadOnlyList<BookingMoneyLine> Lines)
{
    public decimal ChannelShare { get; init; }

    public decimal GuestShare { get; init; }

    public decimal? ChannelCommissionPercent { get; init; }

    public decimal? ChannelPaymentFee { get; init; }

    public BookingCardCost? CardCost { get; init; }
}

public static class BookingMoney
{
    public static BookingMoneyFacts FactsOf(Booking booking)
    {
        ArgumentNullException.ThrowIfNull(booking);
        // The base price of a booking includes the cleaning fee; the panel shows the two apart.
        var cleaning = Math.Clamp(booking.CleaningFee, 0m, Math.Max(booking.BasePrice, 0m));
        var currency = StayCurrency.ForProperty(booking.Property);
        return new BookingMoneyFacts(
            booking.TotalPrice,
            booking.BasePrice - cleaning,
            cleaning,
            booking.TouristTax,
            currency,
            OtaChannelActionPolicy.IsChannelBooking(booking),
            booking.OtaCompanyCollect,
            booking.OtaCommission,
            DateOnly.FromDateTime(booking.CheckInDate),
            booking.Property.Timezone,
            booking.Payments
                .Select(p => new BookingMoneyPayment(p.Status, p.Amount, p.RefundedAmount, p.ProcessedAt, p.StripePaymentIntentId != null)
                {
                    ProviderFee = string.Equals(p.ProviderBalanceCurrency, currency, StringComparison.OrdinalIgnoreCase) ? p.ProviderFeeAmount : null,
                })
                .ToList())
        {
            Nights = (booking.CheckOutDate.Date - booking.CheckInDate.Date).Days,
            ChannelNet = booking.OtaNetAmount,
        };
    }

    public static BookingMoneyFacts FactsOf(Booking booking, IEnumerable<BookingMoneyCharge> charges, BookingMoneyTax? tax = null) =>
        FactsOf(booking) with { Charges = charges.ToList(), Tax = tax };

    // What the host still has to collect from the guest, as the booking's money panel says it; a cancelled booking has nothing left to collect.
    public static decimal ToCollectFromGuest(
        Booking booking, IEnumerable<BookingPaymentFact> payments, IEnumerable<BookingMoneyCharge>? charges = null)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(payments);
        if (booking.Status == BookingStatus.Cancelled)
            return 0m;

        var facts = FactsOf(booking, charges ?? []) with
        {
            Payments = payments.Select(p => new BookingMoneyPayment(p.Status, p.Amount, p.RefundedAmount, null, false)).ToList(),
        };
        return Summarize(facts).ToCollectFromGuest;
    }

    public static BookingMoneySummary Summarize(BookingMoneyFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var paid = BookingListRules.PaidAmount(facts.Payments.Select(p => new BookingPaymentFact(p.Status, p.Amount, p.RefundedAmount)));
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

        var tax = TaxOf(facts, channelPays, paid);
        var ownCharges = facts.Charges.Where(c => !c.InPrice).ToList();
        var bookingShare = facts.Total - (tax.InTotal && tax.OnItsOwn ? tax.Amount : 0m);
        var bookingDue = Math.Max(0m, bookingShare - paid);
        var guestExtra = ownCharges.Sum(c => c.Amount) + (tax.OnItsOwn ? tax.Amount : 0m);
        var guestExtraPaid = ownCharges.Where(c => c.Settled).Sum(c => c.Amount) + (tax.OnItsOwn ? tax.Settled : 0m);
        // A payment of the booking that covers the tax too is the same money as the tax collected on its own: counted once.
        var taxInPayments = tax.OnItsOwn ? Math.Clamp(paid - bookingShare, 0m, tax.Settled) : 0m;
        var fromGuest = (channelPays ? 0m : bookingDue) + guestExtra - guestExtraPaid;
        var fromChannel = channelPays ? bookingDue : 0m;
        var commission = facts.ChannelBooking ? facts.ChannelCommission : null;

        return new BookingMoneySummary(
            facts.Currency,
            bookingShare + guestExtra,
            paid + guestExtraPaid - taxInPayments,
            fromGuest + fromChannel,
            fromGuest,
            fromChannel,
            collector,
            commission,
            PayoutOf(facts, collector, bookingShare, paid),
            LinesOf(facts, payer, tax))
        {
            ChannelShare = channelPays ? bookingShare : 0m,
            GuestShare = (channelPays ? 0m : bookingShare) + guestExtra,
            ChannelCommissionPercent = commission is { } kept && bookingShare > 0m ? Math.Round(kept * 100m / bookingShare, 1) : null,
            ChannelPaymentFee = channelPays && PaymentFeeOf(facts, bookingShare) is > 0m and { } fee ? fee : null,
            CardCost = CardCostOf(facts.Payments),
        };
    }

    private readonly record struct TaxShare(decimal Amount, bool InTotal, bool OnItsOwn, decimal Settled, BookingMoneyPayer Payer);

    private static TaxShare TaxOf(BookingMoneyFacts facts, bool channelPays, decimal paid)
    {
        var hostCollects = facts.Tax?.Collector == TouristTaxCollector.Host;
        var priced = facts.TouristTax > 0m;
        var amount = priced ? facts.TouristTax : hostCollects ? facts.Tax?.AmountDue ?? 0m : 0m;
        // A portal gives the tax beside its total when the host is the one who collects it; a direct booking does when the stay alone makes its total.
        var inTotal = priced && (facts.Stay + facts.Cleaning + facts.TouristTax <= facts.Total
            || (!facts.ChannelBooking && facts.Stay + facts.Cleaning != facts.Total));
        var paidApart = facts.Tax is { } own && (own.PaidAtProperty || own.Collected > 0m);
        var onItsOwn = amount > 0m && (!inTotal || (channelPays && hostCollects) || paidApart);
        var payer = channelPays && !(hostCollects && onItsOwn) ? BookingMoneyPayer.Channel : BookingMoneyPayer.Guest;
        // A tax the portal keeps outside its total and collects itself never passes through the host.
        if (onItsOwn && payer == BookingMoneyPayer.Channel)
        {
            // Unless the payments received went over the total by exactly that tax: then it did pass, and hiding it reads as money taken in excess.
            return paid - facts.Total == amount
                ? new TaxShare(amount, false, true, amount, BookingMoneyPayer.Guest)
                : new TaxShare(0m, false, false, 0m, payer);
        }

        var settled = facts.Tax is null ? 0m : facts.Tax.PaidAtProperty ? amount : Math.Clamp(facts.Tax.Collected, 0m, amount);
        if (onItsOwn && !inTotal)
            settled = Math.Max(settled, Math.Clamp(paid - facts.Total, 0m, amount));
        return new TaxShare(amount, inTotal, onItsOwn, settled, payer);
    }

    private static List<BookingMoneyLine> LinesOf(BookingMoneyFacts facts, BookingMoneyPayer payer, TaxShare tax)
    {
        var lines = new List<BookingMoneyLine>
        {
            new(BookingMoneyLineKind.Stay, facts.Stay, payer)
            {
                Nights = facts.Nights > 0 ? facts.Nights : null,
                PricePerNight = PricePerNight(facts.Stay, facts.Nights),
            },
        };
        if (facts.Cleaning != 0m)
            lines.Add(new(BookingMoneyLineKind.Cleaning, facts.Cleaning, payer));
        if (tax.Amount != 0m)
        {
            lines.Add(new(BookingMoneyLineKind.TouristTax, tax.Amount, tax.Payer)
            {
                Tax = facts.Tax,
                Settled = tax.OnItsOwn ? tax.Settled >= tax.Amount : null,
            });
        }

        var inPrice = facts.Charges.Where(c => c.InPrice).ToList();
        lines.AddRange(inPrice.Select(c => new BookingMoneyLine(BookingMoneyLineKind.Extra, c.Amount, payer) { Charge = c }));
        var rest = facts.Total - facts.Stay - facts.Cleaning - (tax.InTotal ? tax.Amount : 0m) - inPrice.Sum(c => c.Amount);
        if (rest > 0m)
            lines.Add(new(BookingMoneyLineKind.Extra, rest, payer));
        lines.AddRange(facts.Charges.Where(c => !c.InPrice)
            .Select(c => new BookingMoneyLine(BookingMoneyLineKind.Extra, c.Amount, BookingMoneyPayer.Guest) { Charge = c, Settled = c.Settled }));
        return lines;
    }

    // Guests taxed at different rates (reduced or seasonal) have no single rate to show.
    public static decimal? RatePerNight(IEnumerable<(decimal Amount, int Nights)> guests)
    {
        var rates = guests.Select(g => PricePerNight(g.Amount, g.Nights)).Distinct().ToList();
        return rates is [{ } rate] ? rate : null;
    }

    // Nights at different prices have no single price: nothing is shown rather than an average the guest was never quoted.
    private static decimal? PricePerNight(decimal stay, int nights) =>
        nights > 0 && stay > 0m && Math.Round(stay / nights, 2) * nights == stay ? Math.Round(stay / nights, 2) : null;

    private static decimal? PaymentFeeOf(BookingMoneyFacts facts, decimal bookingShare) =>
        facts.ChannelNet is { } net ? bookingShare - (facts.ChannelCommission ?? 0m) - net : null;

    // Only the payments whose fee Stripe already told: a payment still waiting for it is not counted as free of cost.
    private static BookingCardCost? CardCostOf(IReadOnlyList<BookingMoneyPayment> payments)
    {
        var known = payments
            .Where(p => p.ThroughStripe && p.ProviderFee is > 0m
                        && p.Status is (PaymentStatus.Completed or PaymentStatus.PartiallyRefunded))
            .ToList();
        if (known.Count == 0)
            return null;

        var charged = known.Sum(p => p.Amount);
        var fee = known.Sum(p => p.ProviderFee ?? 0m);
        return new BookingCardCost(charged, fee, charged - known.Sum(p => p.RefundedAmount) - fee);
    }

    private static BookingPayout? PayoutOf(BookingMoneyFacts facts, BookingMoneyCollector collector, decimal bookingShare, decimal collected)
    {
        if (collector == BookingMoneyCollector.Channel)
        {
            // The portals pay out the day after the arrival, in the property's own calendar.
            return new BookingPayout(facts.ChannelNet ?? bookingShare - (facts.ChannelCommission ?? 0m), facts.Arrival.AddDays(1), BookingPayoutSource.Channel);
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
