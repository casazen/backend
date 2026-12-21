using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Owners.Services;

public class OwnerMonthlyStatementRulesTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Lake = Guid.NewGuid();
    private static readonly Guid Swiss = Guid.NewGuid();

    [Theory]
    [InlineData("2026-11", 2026, 11)]
    [InlineData("2000-01", 2000, 1)]
    public void ParsePeriod_YearDashMonth_IsRead(string period, int year, int month)
    {
        Assert.Equal((year, month), OwnerMonthlyStatementRules.ParsePeriod(period));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026-13")]
    [InlineData("2026-1")]
    [InlineData("1999-12")]
    [InlineData("2026/11")]
    [InlineData("+026-11")]
    public void ParsePeriod_Malformed_IsRefused(string? period)
    {
        var error = Assert.Throws<DomainRuleException>(() => OwnerMonthlyStatementRules.ParsePeriod(period));
        Assert.Equal(OwnerAccountingErrors.PeriodInvalid, error.Code);
    }

    [Theory]
    [InlineData(null, OwnerTransferState.Recorded)]
    [InlineData(WireBatchStatus.Generated, OwnerTransferState.Scheduled)]
    [InlineData(WireBatchStatus.Downloaded, OwnerTransferState.Sent)]
    [InlineData(WireBatchStatus.Paid, OwnerTransferState.Paid)]
    public void TransferStateOf_FollowsTheBankFile(WireBatchStatus? batch, OwnerTransferState expected)
    {
        Assert.Equal(expected, OwnerMonthlyStatementRules.TransferStateOf(batch));
    }

    [Fact]
    public void Netted_ALineReversedInTheMonth_CancelsOut_AReversalOfAnEarlierMonthStays()
    {
        var original = Entry(OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.OwnerCharge, -30m, Lake);
        var reversal = Entry(OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.OwnerCharge, 30m, Lake);
        reversal.ReversesEntryId = original.Id;
        var late = Entry(OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.OwnerCharge, 12m, Lake);
        late.ReversesEntryId = Guid.NewGuid();

        Assert.Equal([late], OwnerMonthlyStatementRules.Netted([original, reversal, late]));
    }

    [Fact]
    public void Build_StaysExpensesAndCurrencies_NetBeforeWithholding_SaldoApart()
    {
        var booking = new OwnerMonthlyBookingFacts(Guid.NewGuid(), Lake, "CZ-TEST1", new DateOnly(2026, 10, 10), new DateOnly(2026, 10, 13), OwnerPortalChannel.BookingCom);
        var revenue = Entry(OwnerLedgerEntryType.BookingRevenue, OwnerLedgerSourceType.Payment, 1050m, Lake);
        var channel = Entry(OwnerLedgerEntryType.ChannelFee, OwnerLedgerSourceType.Booking, -186m, Lake);
        var commission = Entry(OwnerLedgerEntryType.AgencyCommission, OwnerLedgerSourceType.Payment, -172.80m, Lake);
        var cleaning = Entry(OwnerLedgerEntryType.OwnerCharge, OwnerLedgerSourceType.MandateFlatFee, -60m, Lake);
        var intervention = Entry(OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.InterventionRequest, -120m, Lake, "TEST riparazione");
        var francs = Entry(OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.OwnerCharge, -40m, Swiss, currency: "CHF");
        var payment = Entry(OwnerLedgerEntryType.OwnerPayment, OwnerLedgerSourceType.OwnerPayout, -498.65m, null);
        var withholding = Entry(OwnerLedgerEntryType.Withholding, OwnerLedgerSourceType.OwnerPayout, -132.55m, null);
        var transfer = new OwnerMonthlyTransfer(Guid.NewGuid(), new DateOnly(2026, 11, 5), null, OwnerTransferState.Recorded, "EUR", 379.65m, 1m, 378.65m, null);

        var statement = OwnerMonthlyStatementRules.Build(new OwnerMonthlyStatementInput(
            Owner, "TEST Proprietario", 2026, 10, OwnerNetStatus.Estimate, OwnerStatementAudience.Owner,
            [revenue, channel, commission, cleaning, intervention, francs, payment, withholding],
            new Dictionary<Guid, OwnerMonthlyBookingFacts> { [revenue.Id] = booking, [channel.Id] = booking, [commission.Id] = booking, [cleaning.Id] = booking },
            [new OwnerMonthlyPropertyFacts(Lake, "TEST Lago", "LAG", 3, 0, 31), new OwnerMonthlyPropertyFacts(Swiss, "TEST Lugano", null, 0, 2, 31)],
            [],
            [transfer]));

        var lake = Assert.Single(statement.Properties, p => p.PropertyId == Lake);
        var stay = Assert.Single(lake.Bookings);
        Assert.Equal((1050m, -186m, -172.80m, -60m, 631.20m), (stay.Stay, stay.ChannelCommission, stay.AgencyCommission, stay.Costs, stay.Net));
        var expense = Assert.Single(lake.Expenses);
        Assert.Equal((OwnerMonthlyLineKind.Intervention, -120m, "TEST riparazione"), (expense.Kind, expense.Amount, expense.Description));
        Assert.Equal(511.20m, Assert.Single(lake.Totals).OwnerNet);
        Assert.Equal(["CHF", "EUR"], statement.Totals.Select(t => t.Currency));
        Assert.Equal(-40m, statement.Totals[0].OwnerNet);
        Assert.Equal((511.20m, 1m), (statement.Totals[1].OwnerNet, statement.Totals[1].Withholding));
        Assert.Empty(statement.OwnerLines);
        Assert.Equal([new OwnerMonthlyAmount("EUR", 378.65m)], statement.Saldo);
        Assert.Equal(new OwnerMonthlyNights(3, 2, 62, OwnerMonthlyStatementRules.Occupancy(3, 62)), statement.Nights);
    }

    [Fact]
    public void Build_PropertyNotGranted_ItsStaysAndExpensesAreLeftOut()
    {
        var hidden = Entry(OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.OwnerCharge, -40m, Swiss);

        var statement = OwnerMonthlyStatementRules.Build(new OwnerMonthlyStatementInput(
            Owner, "TEST Proprietario", 2026, 10, OwnerNetStatus.Final, OwnerStatementAudience.Owner, [hidden],
            new Dictionary<Guid, OwnerMonthlyBookingFacts>(), [new OwnerMonthlyPropertyFacts(Lake, "TEST Lago", null, 0, 0, 31)], [], []));

        Assert.Empty(Assert.Single(statement.Properties).Expenses);
        Assert.Empty(statement.Totals);
    }

    private static OwnerLedgerEntry Entry(
        OwnerLedgerEntryType type, OwnerLedgerSourceType source, decimal amount, Guid? property, string? description = null, string currency = "EUR") => new()
        {
            PropertyOwnerId = Owner,
            PropertyId = property,
            EntryType = type,
            SourceType = source,
            SourceId = Guid.NewGuid(),
            ServiceDate = new DateOnly(2026, 10, 15),
            StatementCurrency = currency,
            OriginalCurrency = currency,
            Amount = amount,
            Description = description,
        };
}
