using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities.Enums;
using Xunit;

namespace Casazen.Tests.Unit.Bookings.Services;

public class BookingLineFiscalRulesTests
{
    private static readonly BookingIssuedFiscalLine StayReceipt = new(FiscalLineType.Accommodation, "TEST-RIC-1", new DateOnly(2026, 12, 1));

    [Fact]
    public void Of_ALineADocumentCarries_IsIssuedWithItsNumber()
    {
        var later = new BookingIssuedFiscalLine(FiscalLineType.Accommodation, "TEST-RIC-2", new DateOnly(2026, 12, 5));

        var fiscal = BookingLineFiscalRules.Of(BookingMoneyLineKind.Stay, [StayReceipt, later], stayCancelled: false);

        Assert.Equal(BookingLineFiscalState.Issued, fiscal.State);
        Assert.Equal("TEST-RIC-2", fiscal.DocumentNumber);
    }

    [Fact]
    public void Of_ALineNoDocumentCarries_IsToIssue()
    {
        var fiscal = BookingLineFiscalRules.Of(BookingMoneyLineKind.Cleaning, [StayReceipt], stayCancelled: false);

        Assert.Equal(new BookingLineFiscal(BookingLineFiscalState.ToIssue, null), fiscal);
    }

    [Theory]
    [InlineData(BookingMoneyLineKind.TouristTax, false)]
    [InlineData(BookingMoneyLineKind.Stay, true)]
    public void Of_TheTouristTaxOrACancelledStay_NeedNoDocument(BookingMoneyLineKind kind, bool cancelled)
    {
        Assert.Equal(BookingLineFiscalState.NotRequired, BookingLineFiscalRules.Of(kind, [], cancelled).State);
    }

    [Theory]
    [InlineData(FiscalLineType.ExtraService)]
    [InlineData(FiscalLineType.Recharge)]
    [InlineData(FiscalLineType.Other)]
    public void Of_AnExtra_IsCarriedByAnyLineOfExtras(FiscalLineType type)
    {
        var fiscal = BookingLineFiscalRules.Of(BookingMoneyLineKind.Extra, [new(type, "TEST-FT-9", new DateOnly(2026, 12, 2))], false);

        Assert.Equal(BookingLineFiscalState.Issued, fiscal.State);
    }

    [Fact]
    public void WithFiscal_FillsEveryLineOfTheSummary()
    {
        var facts = new BookingMoneyFacts(380m, 300m, 50m, 30m, "EUR", false, null, null, new DateOnly(2026, 12, 20), "Europe/Rome", []);

        var money = BookingLineFiscalRules.WithFiscal(BookingMoney.Summarize(facts), [StayReceipt], stayCancelled: false);

        Assert.All(money.Lines, line => Assert.NotNull(line.Fiscal));
        Assert.Equal(BookingLineFiscalState.Issued, money.Lines.Single(l => l.Kind == BookingMoneyLineKind.Stay).Fiscal!.State);
        Assert.Equal(BookingLineFiscalState.ToIssue, money.Lines.Single(l => l.Kind == BookingMoneyLineKind.Cleaning).Fiscal!.State);
        Assert.Equal(BookingLineFiscalState.NotRequired, money.Lines.Single(l => l.Kind == BookingMoneyLineKind.TouristTax).Fiscal!.State);
    }

    [Fact]
    public void WithFiscal_EachExtraReadsItsOwnDocument()
    {
        var issuedFor = Guid.NewGuid();
        BookingMoneyCharge[] charges =
        [
            new(issuedFor, "Late check-out", 30m, false, true),
            new(Guid.NewGuid(), "Culla", 12m, false, true),
        ];
        var money = BookingMoney.Summarize(new BookingMoneyFacts(
            100m, 100m, 0m, 0m, "EUR", false, null, null, new DateOnly(2026, 12, 22), "Europe/Rome", [])
        { Charges = charges });
        BookingIssuedFiscalLine[] issued =
            [new(FiscalLineType.ExtraService, "TEST-R-1", new DateOnly(2026, 12, 20)) { Description = "Extra", ExtraOrderId = issuedFor }];

        var lines = BookingLineFiscalRules.WithFiscal(money, issued, false).Lines.Where(l => l.Charge is not null).ToList();

        Assert.Equal([BookingLineFiscalState.Issued, BookingLineFiscalState.ToIssue], lines.Select(l => l.Fiscal!.State));
    }
}
