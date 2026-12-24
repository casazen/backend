using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Entities;
using Casazen.Core.Bookings.Enums;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;

namespace Casazen.Web.Bookings.DTOs;

public sealed record BookingPaymentLinkRequest(
    [property: Range(typeof(decimal), "0.01", "1000000")] decimal? Amount,
    [property: MaxLength(BookingPaymentLinkOptions.DescriptionMaxLength)] string? Description,
    bool Send = true);

public sealed record BookingNoteCreateRequest(BookingNoteAudience? Audience, [MaxLength(BookingNote.TextMaxLength + 100)] string? Text);

public sealed record BookingNoteUpdateRequest([MaxLength(BookingNote.TextMaxLength + 100)] string? Text);

public sealed record BookingNoteDto(
    Guid Id, BookingNoteAudience Audience, string Text, string AuthorName, DateTime CreatedAt, DateTime UpdatedAt, bool CanEdit)
{
    public static BookingNoteDto From(BookingNoteView note, BookingNoteAuthor caller) => new(
        note.Id, note.Audience, note.Text, note.AuthorName, note.CreatedAt, note.UpdatedAt,
        caller.IsAdmin || string.Equals(note.AuthorUserId, caller.UserId, StringComparison.Ordinal));
}

public sealed record BookingMoneyLineDto(
    BookingMoneyLineKind Kind, string Label, decimal Amount, BookingMoneyPayer Payer, BookingLineFiscalState? FiscalDocument, string? FiscalDocumentNumber)
{
    public int? Nights { get; init; }

    public decimal? PricePerNight { get; init; }

    public bool? Settled { get; init; }

    public BookingMoneyChargeDto? Charge { get; init; }

    public BookingMoneyTaxDto? Tax { get; init; }
}

public sealed record BookingMoneyChargeDto(
    Guid Id,
    string Name,
    decimal Amount,
    bool InPrice,
    bool Settled,
    bool AddedByHost,
    DateTime? SettledAt,
    BookingChargeSettlement? SettledWith,
    string? AgreedTime,
    GuestHostExtraCalendar? AgreedCalendar,
    DateOnly? CreditedOn)
{
    public static BookingMoneyChargeDto From(BookingMoneyCharge c) => new(
        c.Id, c.Name, c.Amount, c.InPrice, c.Settled, c.AddedByHost, c.SettledAt, c.SettledWith,
        c.AgreedTime?.ToString("HH:mm", CultureInfo.InvariantCulture), c.AgreedCalendar, c.CreditedOn);
}

public sealed record BookingMoneyTaxDto(
    int TaxedGuests, int ExemptGuests, int Nights, decimal? RatePerNight, bool PaidAtProperty, DateTime? CollectedAt)
{
    public static BookingMoneyTaxDto From(BookingMoneyTax t) => new(
        t.TaxedGuests, t.ExemptGuests, t.Nights, t.RatePerNight, t.PaidAtProperty, t.CollectedAt);
}

public sealed record BookingChargeRequest([MaxLength(BookingChargeRules.NameMaxLength + 100)] string? Name, decimal Amount);

public sealed record BookingChargeCollectRequest([Required] PaymentMethod? Method, DateOnly? ReceivedOn);

public sealed record BookingChargeLinkRequest(bool Send);

public sealed record BookingPayoutDto(decimal Amount, DateOnly? ExpectedOn, BookingPayoutSource Source);

public sealed record BookingMoneyDto(
    string Currency,
    decimal Total,
    decimal Collected,
    decimal ToCollect,
    decimal ToCollectFromGuest,
    decimal ToCollectFromChannel,
    BookingMoneyCollector Collector,
    decimal? ChannelCommission,
    BookingPayoutDto? ExpectedPayout,
    IReadOnlyList<BookingMoneyLineDto> Lines)
{
    public decimal ChannelShare { get; init; }

    public decimal GuestShare { get; init; }

    public decimal? ChannelCommissionPercent { get; init; }

    public decimal? ChannelPaymentFee { get; init; }

    /// <summary>What Stripe kept on the card payments of the booking: what was charged, the fee and what reaches the account (refunds taken out).</summary>
    public BookingCardCost? CardCost { get; init; }

    public static BookingMoneyDto From(BookingMoneySummary money, Func<BookingMoneyLineKind, string> label) => new(
        money.Currency,
        money.Total,
        money.Collected,
        money.ToCollect,
        money.ToCollectFromGuest,
        money.ToCollectFromChannel,
        money.Collector,
        money.ChannelCommission,
        money.ExpectedPayout is { } payout ? new BookingPayoutDto(payout.Amount, payout.ExpectedOn, payout.Source) : null,
        money.Lines.Select(l => new BookingMoneyLineDto(l.Kind, l.Charge?.Name ?? label(l.Kind), l.Amount, l.Payer, l.Fiscal?.State, l.Fiscal?.DocumentNumber)
        {
            Nights = l.Nights,
            PricePerNight = l.PricePerNight,
            Settled = l.Settled,
            Charge = l.Charge is { } charge ? BookingMoneyChargeDto.From(charge) : null,
            Tax = l.Tax is { } tax ? BookingMoneyTaxDto.From(tax) : null,
        }).ToList())
    {
        ChannelShare = money.ChannelShare,
        GuestShare = money.GuestShare,
        ChannelCommissionPercent = money.ChannelCommissionPercent,
        ChannelPaymentFee = money.ChannelPaymentFee,
        CardCost = money.CardCost,
    };
}
