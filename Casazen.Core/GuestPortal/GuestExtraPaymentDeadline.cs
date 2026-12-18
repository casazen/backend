namespace Casazen.Core.GuestPortal;

public static class GuestExtraPaymentDeadline
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(48);
    public static readonly TimeSpan BeforeService = TimeSpan.FromHours(12);
    public static readonly TimeSpan MinimumWindow = TimeSpan.FromHours(2);
    public static readonly TimeSpan FirstReminder = TimeSpan.FromHours(24);
    public static readonly TimeSpan LastReminder = TimeSpan.FromHours(2);

    // The host may approve close to the service: the guest still gets a short, real window, never one that ends after the service starts.
    public static DateTime DueAt(DateTime approvedAtUtc, DateTime serviceStartsAtUtc)
    {
        var due = Min(approvedAtUtc + Window, serviceStartsAtUtc - BeforeService);
        if (due >= approvedAtUtc + MinimumWindow)
            return due;
        var shortest = approvedAtUtc + MinimumWindow;
        return serviceStartsAtUtc > approvedAtUtc ? Min(shortest, serviceStartsAtUtc) : shortest;
    }

    // A reminder is sent at most once per threshold; one whose threshold passed while the job was down is sent late rather than never.
    public static int? ReminderToSend(DateTime nowUtc, DateTime dueAtUtc, int alreadySent)
    {
        if (nowUtc >= dueAtUtc)
            return null;
        var left = dueAtUtc - nowUtc;
        if (alreadySent < 2 && left <= LastReminder)
            return 2;
        if (alreadySent < 1 && left <= FirstReminder)
            return 1;
        return null;
    }

    // The approval e-mail already tells the deadline: a reminder whose threshold has passed by then would repeat it.
    public static int RemindersCoveredByApproval(DateTime approvedAtUtc, DateTime dueAtUtc)
    {
        var left = dueAtUtc - approvedAtUtc;
        return left <= LastReminder ? 2 : left <= FirstReminder ? 1 : 0;
    }

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
}
