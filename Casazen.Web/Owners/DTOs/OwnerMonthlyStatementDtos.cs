using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;

namespace Casazen.Web.Owners.DTOs;

public sealed record OwnerMonthlyLineDto(
    DateOnly Date, OwnerMonthlyLineKind Kind, string Label, string Currency, decimal Amount, string? Reference, string? Description)
{
    public static OwnerMonthlyLineDto From(OwnerMonthlyLine line, Func<OwnerMonthlyLineKind, string> label) =>
        new(line.Date, line.Kind, label(line.Kind), line.Currency, line.Amount, line.Reference, line.Description);
}

public sealed record OwnerMonthlyPropertyDto(
    Guid PropertyId,
    string Name,
    string? ShortCode,
    OwnerMonthlyNights Nights,
    IReadOnlyList<OwnerMonthlyBooking> Bookings,
    IReadOnlyList<OwnerMonthlyLineDto> Expenses,
    IReadOnlyList<OwnerMonthlyPropertyTotals> Totals)
{
    public static OwnerMonthlyPropertyDto From(OwnerMonthlyProperty property, Func<OwnerMonthlyLineKind, string> label) =>
        new(property.PropertyId, property.Name, property.ShortCode, property.Nights, property.Bookings,
            property.Expenses.Select(e => OwnerMonthlyLineDto.From(e, label)).ToList(), property.Totals);
}

public sealed record OwnerMonthlyStatementDto(
    Guid OwnerId,
    string OwnerName,
    int Year,
    int Month,
    OwnerNetStatus Status,
    OwnerMonthlyNights Nights,
    IReadOnlyList<OwnerMonthlyPropertyDto> Properties,
    IReadOnlyList<OwnerPortalOwnStay> OwnStays,
    IReadOnlyList<OwnerMonthlyLineDto> OwnerLines,
    IReadOnlyList<OwnerMonthlyTotals> Totals,
    IReadOnlyList<OwnerMonthlyTransfer> Transfers,
    IReadOnlyList<OwnerMonthlyAmount> Saldo)
{
    public static OwnerMonthlyStatementDto From(OwnerMonthlyStatement statement, Func<OwnerMonthlyLineKind, string> label) =>
        new(statement.OwnerId, statement.OwnerName, statement.Year, statement.Month, statement.Status, statement.Nights,
            statement.Properties.Select(p => OwnerMonthlyPropertyDto.From(p, label)).ToList(), statement.OwnStays,
            statement.OwnerLines.Select(l => OwnerMonthlyLineDto.From(l, label)).ToList(), statement.Totals, statement.Transfers, statement.Saldo);
}

public sealed record OwnerPortalMonthlyStatementDto(Guid AgencyId, string AgencyName, OwnerMonthlyStatementDto Statement);

public sealed record OwnerPortalMonthlyStatementsDto(int Year, int Month, IReadOnlyList<OwnerPortalMonthlyStatementDto> Statements)
{
    public static OwnerPortalMonthlyStatementsDto From(OwnerPortalMonthlyStatements page, Func<OwnerMonthlyLineKind, string> label) =>
        new(page.Year, page.Month,
            page.Statements.Select(s => new OwnerPortalMonthlyStatementDto(s.AgencyId, s.AgencyName, OwnerMonthlyStatementDto.From(s.Statement, label))).ToList());
}
