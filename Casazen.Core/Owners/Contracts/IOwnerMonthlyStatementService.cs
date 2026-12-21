using Casazen.Core.Owners.Services;
using Casazen.Core.Services;

namespace Casazen.Core.Owners.Contracts;

public enum OwnerStatementAudience
{
    Agency,
    Owner,
}

public enum OwnerMonthlyLineKind
{
    Intervention,
    Cleaning,
    FlatFee,
    Charge,
    Expense,
    AgencyVat,
    Correction,
    Other,
}

public enum OwnerTransferState
{
    Recorded,
    Scheduled,
    Sent,
    Paid,
}

public sealed record OwnerMonthlyBooking(
    string BookingRef,
    DateOnly Arrival,
    DateOnly Departure,
    int Nights,
    OwnerPortalChannel Channel,
    string Currency,
    decimal Stay,
    decimal ChannelCommission,
    decimal AgencyCommission,
    decimal Costs,
    decimal Net);

public sealed record OwnerMonthlyLine(
    DateOnly Date,
    OwnerMonthlyLineKind Kind,
    string Currency,
    decimal Amount,
    string? Reference,
    string? Description);

public sealed record OwnerMonthlyNights(int Booked, int OwnStays, int Available, decimal Occupancy);

public sealed record OwnerMonthlyPropertyTotals(
    string Currency,
    decimal Stay,
    decimal ChannelCommission,
    decimal AgencyCommission,
    decimal Costs,
    decimal Expenses,
    decimal OwnerNet);

public sealed record OwnerMonthlyProperty(
    Guid PropertyId,
    string Name,
    string? ShortCode,
    OwnerMonthlyNights Nights,
    IReadOnlyList<OwnerMonthlyBooking> Bookings,
    IReadOnlyList<OwnerMonthlyLine> Expenses,
    IReadOnlyList<OwnerMonthlyPropertyTotals> Totals);

// OwnerNet is the «Netto proprietario»: before the withholding and before any transfer.
public sealed record OwnerMonthlyTotals(
    string Currency,
    decimal Stay,
    decimal ChannelCommission,
    decimal AgencyCommission,
    decimal Costs,
    decimal Expenses,
    decimal Adjustments,
    decimal OwnerNet,
    decimal Withholding);

public sealed record OwnerMonthlyTransfer(
    Guid PayoutId,
    DateOnly PaidOn,
    DateOnly? ExecutionDate,
    OwnerTransferState State,
    string Currency,
    decimal Gross,
    decimal Withholding,
    decimal Net,
    string? Reference);

public sealed record OwnerMonthlyAmount(string Currency, decimal Amount);

public sealed record OwnerMonthlyStatement(
    Guid OwnerId,
    string OwnerName,
    int Year,
    int Month,
    OwnerNetStatus Status,
    OwnerMonthlyNights Nights,
    IReadOnlyList<OwnerMonthlyProperty> Properties,
    IReadOnlyList<OwnerPortalOwnStay> OwnStays,
    IReadOnlyList<OwnerMonthlyLine> OwnerLines,
    IReadOnlyList<OwnerMonthlyTotals> Totals,
    IReadOnlyList<OwnerMonthlyTransfer> Transfers,
    IReadOnlyList<OwnerMonthlyAmount> Saldo);

public sealed record OwnerPortalMonthlyStatement(Guid AgencyId, string AgencyName, OwnerMonthlyStatement Statement);

public sealed record OwnerPortalMonthlyStatements(int Year, int Month, IReadOnlyList<OwnerPortalMonthlyStatement> Statements);

public sealed record OwnerPayoutScheduleRow(
    Guid PayoutId,
    Guid OwnerId,
    string OwnerName,
    DateOnly Date,
    DateOnly PaidOn,
    DateOnly? ExecutionDate,
    OwnerTransferState State,
    bool Upcoming,
    int StatementYear,
    int StatementMonth,
    string Currency,
    decimal Gross,
    decimal Withholding,
    decimal Net,
    string? Reference,
    int? SlipNumber);

public sealed record OwnerPayoutScheduleTotals(string Currency, decimal Upcoming, decimal Past, int UpcomingCount, int PastCount);

public sealed record OwnerPayoutSchedule(
    DateOnly From,
    DateOnly To,
    DateOnly Today,
    IReadOnlyList<OwnerPayoutScheduleRow> Rows,
    IReadOnlyList<OwnerPayoutScheduleTotals> Totals);

// PropertyId null: the lines of the owner no property carries, the transfers and the withholding above all.
public sealed record OwnerPropertyBalance(
    Guid OwnerId,
    string OwnerName,
    Guid? PropertyId,
    string? PropertyName,
    string Currency,
    decimal Balance);

// What an owner-portal caller may see: the properties its accounting grants name, and those of them where it may also see the stays.
public sealed record OwnerStatementView(IReadOnlyCollection<Guid> PropertyIds, IReadOnlyCollection<Guid> StayPropertyIds);

public interface IOwnerMonthlyStatementService
{
    // One statement for the owner and the month, across all its properties. A view that leaves out some of them hides the lines of the owner, the transfers and
    // the saldo too: they are not split by property, so they would show amounts of the hidden ones.
    Task<OwnerMonthlyStatement> GetStatementAsync(
        Guid orgId,
        Guid ownerId,
        int year,
        int month,
        OwnerStatementAudience audience,
        OwnerStatementView? view = null,
        CancellationToken ct = default);

    Task<OwnerPayoutSchedule> GetPayoutScheduleAsync(Guid orgId, DateOnly? from, DateOnly? to, Guid? ownerId, CancellationToken ct = default);

    Task<IReadOnlyList<OwnerPropertyBalance>> GetPropertyBalancesAsync(Guid orgId, Guid? ownerId, CancellationToken ct = default);
}

public interface IOwnerPortalMonthlyStatementService
{
    Task<OwnerPortalMonthlyStatements> GetAsync(OwnerPortalAccess access, int year, int month, CancellationToken ct = default);
}
