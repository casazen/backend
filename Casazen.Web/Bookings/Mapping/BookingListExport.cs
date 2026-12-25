using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Bookings.Mapping;

/// <summary>The columns of the bookings page, by the names the page gives them.</summary>
public enum BookingListColumn
{
    Guest,
    Dates,
    Channel,
    Status,
    Payment,
    Total,
    Email,
    Code,
    CheckIn,
    CheckOut,
    Guests,
}

/// <summary>The bookings page as a file: the same filters, the same order and the same reach, with every row and not only those of one page.</summary>
public static class BookingListExport
{
    // In the order of the file with every column.
    private enum Cell
    {
        Code,
        Property,
        Guest,
        Email,
        Arrival,
        Departure,
        Nights,
        Guests,
        Channel,
        Status,
        Total,
        Currency,
        Payment,
        Paid,
    }

    /// <param name="columns">None is all of them.</param>
    public static async Task<byte[]> CsvAsync(
        IBookingSearchService bookings, HostScope scope, BookingSearchCriteria filters, IReadOnlyCollection<BookingListColumn> columns,
        IStringLocalizer<SharedResources> t, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bookings);
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(t);

        var cells = (columns.Count == 0 ? Enum.GetValues<Cell>() : columns.SelectMany(CellsOf).Distinct())
            .Where(cell => cell != Cell.Paid || filters.IncludePaidAmount)
            .ToList();
        var rows = new List<IReadOnlyList<object?>> { cells.ConvertAll<object?>(cell => t[$"BookingExport{cell}"].Value) };
        for (var page = 1; ; page++)
        {
            var found = await bookings.SearchAsync(scope, filters with { Page = page, PageSize = BookingSearchCriteria.MaxPageSize }, cancellationToken);
            if (found.TotalCount >= CsvWriter.MaxRows)
                throw new DomainRuleException("csv_too_many_rows", "CsvTooManyRows", CsvWriter.MaxRows);

            rows.AddRange(found.Items.Select(booking => cells.ConvertAll(cell => ValueOf(cell, booking, found.Details.GetValueOrDefault(booking.Id), t))));
            if (found.Items.Count < BookingSearchCriteria.MaxPageSize)
                return CsvWriter.Write(rows);
        }
    }

    // One thing in each cell, so the file can be sorted and added up: a column of the page that shows two is two here.
    private static Cell[] CellsOf(BookingListColumn column) => column switch
    {
        BookingListColumn.Guest => [Cell.Guest, Cell.Property],
        BookingListColumn.Dates => [Cell.Arrival, Cell.Departure, Cell.Nights],
        BookingListColumn.Channel => [Cell.Channel],
        BookingListColumn.Status => [Cell.Status],
        BookingListColumn.Payment => [Cell.Payment, Cell.Paid],
        BookingListColumn.Total => [Cell.Total, Cell.Currency],
        BookingListColumn.Email => [Cell.Email],
        BookingListColumn.Code => [Cell.Code],
        BookingListColumn.CheckIn => [Cell.Arrival],
        BookingListColumn.CheckOut => [Cell.Departure],
        BookingListColumn.Guests => [Cell.Guests],
        _ => throw new ArgumentOutOfRangeException(nameof(column), column, "Not a column of the bookings page."),
    };

    private static object? ValueOf(Cell cell, Booking booking, BookingRowDetails? details, IStringLocalizer<SharedResources> t)
    {
        var (arrival, departure) = (DateOnly.FromDateTime(booking.CheckInDate), DateOnly.FromDateTime(booking.CheckOutDate));
        return cell switch
        {
            Cell.Code => BookingCodes.Format(booking.BookingCode),
            Cell.Property => booking.Property?.Name,
            Cell.Guest => $"{booking.Guest?.FirstName} {booking.Guest?.LastName}".Trim(),
            Cell.Email => booking.Guest?.Email,
            Cell.Arrival => arrival,
            Cell.Departure => departure,
            Cell.Nights => departure.DayNumber - arrival.DayNumber,
            Cell.Guests => booking.NumberOfGuests,
            Cell.Channel => ChannelName(BookingListRules.ChannelOf(booking.Source), t),
            Cell.Status => t[booking.NoShowAt is null ? $"BookingExportStatus{booking.Status}" : "BookingExportStatusNoShow"].Value,
            Cell.Total => booking.TotalPrice,
            Cell.Currency => StayCurrency.ForProperty(booking.Property),
            Cell.Payment => t[$"BookingExportPayment{details?.PaymentState ?? BookingPaymentState.None}"].Value,
            Cell.Paid => details?.PaidAmount,
            _ => throw new ArgumentOutOfRangeException(nameof(cell), cell, "Not a cell of the file."),
        };
    }

    private static string ChannelName(BookingChannel channel, IStringLocalizer<SharedResources> t) => channel switch
    {
        BookingChannel.Direct or BookingChannel.Manual or BookingChannel.Other => t[$"BookingExportChannel{channel}"].Value,
        BookingChannel.BookingCom => "Booking.com",
        BookingChannel.TripAdvisor => "Tripadvisor",
        _ => channel.ToString(),
    };
}
