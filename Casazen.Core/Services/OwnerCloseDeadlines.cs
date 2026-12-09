namespace Casazen.Core.Services;

public enum OwnerCloseAlertStage
{
    Soon = 1,
    LastDays = 2,
    Overdue = 3,
}

/// <summary>An alert of the bell of the administrators of an org: its type (<see cref="PushTypes"/>) and its delivery key, one per org, period and stage.</summary>
public sealed record OwnerCloseAlert(string Type, string DeliveryKey, OwnerCloseAlertStage? Stage, DateOnly? DueDate);

/// <summary>
/// What an org has to do for the month-end close, as of <c>today</c>: the withholding of the previous month and its F24, the withholding of the previous year and its
/// Certificazione Unica, the owners of the previous month still open. Read by <c>IOwnerCloseDeadlineAlertService</c> from the same services the page reads.
/// </summary>
public sealed record OwnerCloseDeadlineFacts(
    decimal MonthWithholding,
    bool MonthF24Exists,
    bool MonthF24Settled,
    decimal YearWithholding,
    bool YearCuFiled,
    int OwnersStillOpen);

/// <summary>
/// When the deadlines of the month-end close are told to the administrators of an org. Each stage is told once (its delivery key), and only in the month the deadline falls in,
/// so the client knows the period from the month of the entry: the F24 of month M in month M+1, the Certificazione Unica of year Y in March of Y+1, the reminder of month M in M+1.
/// </summary>
public static class OwnerCloseDeadlines
{
    // The same thresholds as the countdown of the page «Chiusura mensile»: what the bell says never disagrees with the colour of the card.
    public const int WarningDays = 10;

    public const int LastCallDays = 3;

    // A nudge, not a legal deadline: the statements of the month are usually sent in its first ten days, and the payouts that follow decide the F24 of the month after.
    public const int CloseReminderDay = 10;

    // The Certificazione Unica of the withholding of the short lets is sent by 16 March of the year after (the same date the page shows).
    public static DateOnly CuDueDate(int year) => new(year + 1, 3, 16);

    public static (int Year, int Month) PreviousMonth(DateOnly today)
    {
        var previous = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        return (previous.Year, previous.Month);
    }

    public static OwnerCloseAlertStage? StageOf(DateOnly today, DateOnly due)
    {
        var daysLeft = due.DayNumber - today.DayNumber;
        if (daysLeft < 0)
            return OwnerCloseAlertStage.Overdue;
        if (daysLeft <= LastCallDays)
            return OwnerCloseAlertStage.LastDays;
        return daysLeft <= WarningDays ? OwnerCloseAlertStage.Soon : null;
    }

    public static bool CuInSeason(DateOnly today) => today.Month == 3;

    public static bool CloseReminderInSeason(DateOnly today) => today.Day >= CloseReminderDay;

    public static IReadOnlyList<OwnerCloseAlert> Due(Guid orgId, DateOnly today, OwnerCloseDeadlineFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var alerts = new List<OwnerCloseAlert>();
        var (year, month) = PreviousMonth(today);

        if ((facts.MonthWithholding > 0m || facts.MonthF24Exists) && !facts.MonthF24Settled)
        {
            var due = F24Dates.DueDateOf(year, month);
            if (StageOf(today, due) is { } stage)
            {
                var type = stage == OwnerCloseAlertStage.Overdue ? PushTypes.OwnerF24Overdue : PushTypes.OwnerF24Deadline;
                alerts.Add(new OwnerCloseAlert(type, PushDeliveryKeys.OwnerF24Deadline(orgId, year, month, stage), stage, due));
            }
        }

        if (CuInSeason(today) && facts.YearWithholding > 0m && !facts.YearCuFiled)
        {
            var due = CuDueDate(today.Year - 1);
            if (StageOf(today, due) is { } stage)
            {
                var type = stage == OwnerCloseAlertStage.Overdue ? PushTypes.OwnerCuOverdue : PushTypes.OwnerCuDeadline;
                alerts.Add(new OwnerCloseAlert(type, PushDeliveryKeys.OwnerCuDeadline(orgId, today.Year - 1, stage), stage, due));
            }
        }

        if (CloseReminderInSeason(today) && facts.OwnersStillOpen > 0)
            alerts.Add(new OwnerCloseAlert(PushTypes.OwnerCloseReminder, PushDeliveryKeys.OwnerCloseReminder(orgId, year, month), null, null));

        return alerts;
    }
}

/// <summary>
/// The alerts of the deadlines of the month-end close (<c>Features:OwnerCloseDeadlineAlerts</c>) to the bell of the administrators of each org. Reads only; the delivery keys make a
/// second run of the same day, a retry or another instance write nothing more.
/// </summary>
public interface IOwnerCloseDeadlineAlertService
{
    /// <summary>The active orgs that keep the accounts of their owners and may have something to be told today. Empty while the feature is off.</summary>
    Task<IReadOnlyList<Guid>> CandidateOrganizationsAsync(DateOnly today, CancellationToken cancellationToken = default);

    /// <summary>Writes in the bell of the administrators of <paramref name="orgId"/> what is due today; the number of entries written (one already written is not written again).</summary>
    Task<int> AlertAsync(Guid orgId, DateOnly today, CancellationToken cancellationToken = default);
}
