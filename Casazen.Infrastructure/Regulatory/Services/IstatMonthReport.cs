using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Ross1000;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Regulatory.Services;

/// <summary>The numbers of the stays, house by house and day by day. No guest is in it, and it does not pretend to be the file a region takes.</summary>
public sealed class IstatMonthReport(AppDbContext db, Ross1000DayService days) : IIstatMonthReport
{
    private const string CsvType = "text/csv; charset=utf-8";

    public async Task<IstatReportFile> BuildAsync(HostScope scope, DateOnly month, bool asSheet, string? language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var (from, to) = (month.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), month.AddMonths(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var houses = (await db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId).InScope(scope)
                .Where(p => db.Bookings.Any(b => b.PropertyId == p.Id && b.Status != BookingStatus.Cancelled && b.NoShowAt == null && b.CheckInDate < to && b.CheckOutDate >= from))
                .OrderBy(p => p.Name).ThenBy(p => p.Id)
                .Select(p => new { p.Id, p.OrgId, p.Name, p.CinCode, p.Country }).ToListAsync(ct))
            .Where(p => TouristTaxComune.IsItalianCountry(p.Country)).ToList();

        var culture = ComplianceReviewTexts.CultureOf(language);
        string Say(string key) => IstatMonthTexts.Get($"Report{key}", culture).Replace("{month}", month.ToString("MMMM yyyy", culture), StringComparison.Ordinal);
        var table = new ReportTable(Say("Title"), [Say("House"), "CIN", Say("Day"), Say("Arrivals"), Say("Departures"), Say("Nights"), Say("ToComplete")]);
        foreach (var house in houses)
        {
            var totals = await days.TotalsAsync(house.OrgId, house.Id, month, ct);
            var cin = CinFormat.IsValid(house.CinCode) ? CinFormat.Normalize(house.CinCode) : null;
            foreach (var day in totals.Days)
                table.Add(house.Name, cin, ReportCell.Date(day.Day), day.Arrivals, day.Departures, day.Present, ReportCell.Empty);
            table.Add(
                house.Name, cin, Say("Total"), totals.Days.Sum(d => d.Arrivals), totals.Days.Sum(d => d.Departures), totals.Days.Sum(d => d.Present), totals.StaysToComplete);
        }

        var name = string.Create(CultureInfo.InvariantCulture, $"istat-{ComplianceLightRules.PeriodKey(month)}");
        return asSheet
            ? new IstatReportFile(XlsxWriter.Write([new ReportSheet(Say("Sheet"), table)], CsvWriter.NoLimit), XlsxWriter.ContentType, $"{name}.xlsx")
            : new IstatReportFile(CsvWriter.Write(table, CsvWriter.NoLimit), CsvType, $"{name}.csv");
    }
}
