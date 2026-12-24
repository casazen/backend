using Casazen.Core.Dashboard.Entities;

namespace Casazen.Core.Dashboard.Reports;

public static class ReportEmailSchedule
{
    // A run that did not happen on its day is made up for within these days, then the period is let go.
    public const int CatchUpDays = 3;

    public static DateOnly DueDayOf(ReportEmailFrequency frequency, DateOnly today) => frequency == ReportEmailFrequency.Weekly
        ? today.AddDays(-(((int)today.DayOfWeek + 6) % 7))
        : new DateOnly(today.Year, today.Month, 1);

    public static DateOnly NextDayOf(ReportEmailFrequency frequency, DateOnly today) => frequency == ReportEmailFrequency.Weekly
        ? DueDayOf(frequency, today).AddDays(7)
        : DueDayOf(frequency, today).AddMonths(1);

    public static ReportPeriod PeriodOf(ReportEmailFrequency frequency, DateOnly dueDay) => frequency == ReportEmailFrequency.Weekly
        ? new ReportPeriod(dueDay.AddDays(-7), dueDay.AddDays(-1))
        : new ReportPeriod(dueDay.AddMonths(-1), dueDay.AddDays(-1));

    public static ReportPeriod? DuePeriod(ReportEmailFrequency frequency, DateOnly enabledOn, DateOnly today)
    {
        var due = DueDayOf(frequency, today);
        return enabledOn < due && today.DayNumber - due.DayNumber < CatchUpDays ? PeriodOf(frequency, due) : null;
    }
}
