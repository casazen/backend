using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Bookings.Mapping;

/// <summary>The bookings page as a file: the same filters, the same order and the same reach, with every row and not only those of one page.</summary>
public static class BookingListExport
{
    public static async Task<byte[]> CsvAsync(
        IBookingSearchService bookings, HostScope scope, BookingSearchCriteria filters, IStringLocalizer<SharedResources> t, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bookings);
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(t);

        var rows = new List<IReadOnlyList<object?>> { Header(filters.IncludePaidAmount, t) };
        for (var page = 1; ; page++)
        {
            var found = await bookings.SearchAsync(scope, filters with { Page = page, PageSize = BookingSearchCriteria.MaxPageSize }, cancellationToken);
            if (found.TotalCount >= CsvWriter.MaxRows)
                throw new DomainRuleException("csv_too_many_rows", "CsvTooManyRows", CsvWriter.MaxRows);

            rows.AddRange(found.Items.Select(booking => Row(booking, found.Details.GetValueOrDefault(booking.Id), filters.IncludePaidAmount, t)));
            if (found.Items.Count < BookingSearchCriteria.MaxPageSize)
                return CsvWriter.Write(rows);
        }
    }

    private static List<object?> Header(bool withPaid, IStringLocalizer<SharedResources> t)
    {
        List<object?> header =
        [
            t["BookingExportCode"].Value, t["BookingExportProperty"].Value, t["BookingExportGuest"].Value, t["BookingExportEmail"].Value, t["BookingExportArrival"].Value,
            t["BookingExportDeparture"].Value, t["BookingExportNights"].Value, t["BookingExportGuests"].Value, t["BookingExportChannel"].Value, t["BookingExportStatus"].Value,
            t["BookingExportTotal"].Value, t["BookingExportCurrency"].Value,
        ];
        if (withPaid)
            header.Add(t["BookingExportPaid"].Value);
        return header;
    }

    private static List<object?> Row(Booking booking, BookingRowDetails? details, bool withPaid, IStringLocalizer<SharedResources> t)
    {
        var (arrival, departure) = (DateOnly.FromDateTime(booking.CheckInDate), DateOnly.FromDateTime(booking.CheckOutDate));
        List<object?> row =
        [
            BookingCodes.Format(booking.BookingCode), booking.Property?.Name, $"{booking.Guest?.FirstName} {booking.Guest?.LastName}".Trim(), booking.Guest?.Email, arrival, departure,
            departure.DayNumber - arrival.DayNumber, booking.NumberOfGuests, ChannelName(BookingListRules.ChannelOf(booking.Source), t),
            t[booking.NoShowAt is null ? $"BookingExportStatus{booking.Status}" : "BookingExportStatusNoShow"].Value, booking.TotalPrice, StayCurrency.ForProperty(booking.Property),
        ];
        if (withPaid)
            row.Add(details?.PaidAmount);
        return row;
    }

    private static string ChannelName(BookingChannel channel, IStringLocalizer<SharedResources> t) => channel switch
    {
        BookingChannel.Direct or BookingChannel.Manual or BookingChannel.Other => t[$"BookingExportChannel{channel}"].Value,
        BookingChannel.BookingCom => "Booking.com",
        BookingChannel.TripAdvisor => "Tripadvisor",
        _ => channel.ToString(),
    };
}
