using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

namespace Casazen.Core.Leases;

public static class TenantSepaAuthorization
{
    public const decimal TransactionFee = 1m;

    // What the tenant's page shows: the fee recorded on a payment made or in progress (0 for one without it), the current fee while the
    // installment can be paid online, 0 when it cannot. The page never falls back to an amount of its own.
    public static decimal PublicFee(PublicRentPaymentState state, decimal recordedFee) => state switch
    {
        PublicRentPaymentState.Paid or PublicRentPaymentState.Processing => recordedFee,
        PublicRentPaymentState.Payable => TransactionFee,
        _ => 0m,
    };

    public static DateOnly BlockedFrom(LeaseContract lease)
    {
        var end = RomeCalendar.DateInRome(lease.CurrentTermEndDate);
        return new DateOnly(end.Year, end.Month, 1).AddMonths(1);
    }
    public static bool CanDebit(LeaseContract lease, DateOnly today) =>
        LeaseRenewal.IsInForce(lease.Status) && lease.PartiesAnonymizedAt is null
        && today >= RomeCalendar.DateInRome(lease.StartDate) && today < BlockedFrom(lease);
    public static bool CanAutomate(LeaseContract lease, RentSchedule schedule, RentLedgerEntry entry, DateOnly today) =>
        CanDebit(lease, today) && schedule.IsActive && schedule.SepaAutomaticEnabled
        && schedule.Cadence == RentCadence.Monthly && schedule.SepaPaymentMethodId is not null
        && schedule.SepaAutomaticFrom is { } from && entry.DueDate >= from && entry.DueDate <= today
        && entry.PeriodStart <= RomeCalendar.DateInRome(lease.CurrentTermEndDate)
        && entry.Status == RentLedgerStatus.Scheduled && entry.SepaAutomaticAttemptedAt is null;
}
