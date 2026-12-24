using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Bookings.Services;

public enum BookingLineFiscalState
{
    Issued,
    ToIssue,
    NotRequired,
}

public sealed record BookingLineFiscal(BookingLineFiscalState State, string? DocumentNumber);

public sealed record BookingIssuedFiscalLine(FiscalLineType LineType, string? DocumentNumber, DateOnly? IssueDate)
{
    public string? Description { get; init; }

    public Guid? ExtraOrderId { get; init; }
}

public static class BookingLineFiscalRules
{
    public static BookingLineFiscal Of(BookingMoneyLineKind kind, IReadOnlyCollection<BookingIssuedFiscalLine> issued, bool stayCancelled)
    {
        ArgumentNullException.ThrowIfNull(issued);
        var types = TypesOf(kind);
        var document = issued
            .Where(l => types.Contains(l.LineType))
            .OrderByDescending(l => l.IssueDate)
            .FirstOrDefault();
        if (document is not null)
            return new BookingLineFiscal(BookingLineFiscalState.Issued, document.DocumentNumber);

        // The tourist tax is collected on behalf of the municipality: a document carries it only as an excluded line, so none is owed for it alone.
        if (kind == BookingMoneyLineKind.TouristTax || stayCancelled)
            return new BookingLineFiscal(BookingLineFiscalState.NotRequired, null);

        return new BookingLineFiscal(BookingLineFiscalState.ToIssue, null);
    }

    public static BookingMoneySummary WithFiscal(BookingMoneySummary money, IReadOnlyCollection<BookingIssuedFiscalLine> issued, bool stayCancelled)
    {
        ArgumentNullException.ThrowIfNull(money);
        return money with { Lines = money.Lines.Select(l => l with { Fiscal = Of(l.Kind, l.Charge is { } charge ? issued.Where(i => IsOf(i, charge)).ToList() : issued, stayCancelled) }).ToList() };
    }

    private static bool IsOf(BookingIssuedFiscalLine line, BookingMoneyCharge charge) =>
        line.ExtraOrderId is { } order
            ? order == charge.Id
            : line.Description?.Contains(charge.Name.Split(" × ")[0], StringComparison.OrdinalIgnoreCase) == true;

    private static FiscalLineType[] TypesOf(BookingMoneyLineKind kind) => kind switch
    {
        BookingMoneyLineKind.Stay => [FiscalLineType.Accommodation],
        BookingMoneyLineKind.Cleaning => [FiscalLineType.Cleaning],
        BookingMoneyLineKind.TouristTax => [FiscalLineType.TouristTax],
        _ => [FiscalLineType.ExtraService, FiscalLineType.Recharge, FiscalLineType.Other],
    };
}
