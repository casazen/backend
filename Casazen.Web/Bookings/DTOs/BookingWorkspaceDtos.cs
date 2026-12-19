using System.ComponentModel.DataAnnotations;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Entities;
using Casazen.Core.Bookings.Enums;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Services;

namespace Casazen.Web.Bookings.DTOs;

public sealed record BookingPaymentLinkRequest(
    [property: Range(typeof(decimal), "0.01", "1000000")] decimal? Amount,
    [property: MaxLength(BookingPaymentLinkOptions.DescriptionMaxLength)] string? Description);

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
    BookingMoneyLineKind Kind, string Label, decimal Amount, BookingMoneyPayer Payer, BookingLineFiscalState? FiscalDocument, string? FiscalDocumentNumber);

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
        money.Lines.Select(l => new BookingMoneyLineDto(l.Kind, label(l.Kind), l.Amount, l.Payer, l.Fiscal?.State, l.Fiscal?.DocumentNumber)).ToList());
}
