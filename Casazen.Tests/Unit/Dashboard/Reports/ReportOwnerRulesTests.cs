using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities.Enums;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Reports;

public class ReportOwnerRulesTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid House = Guid.NewGuid();
    private static readonly Guid Stay = Guid.NewGuid();
    private static readonly ReportPeriod January = new(new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31));

    private static ReportOwnerLedgerLine Line(
        OwnerLedgerEntryType type, decimal amount, Guid? booking = null, string currency = "EUR",
        OwnerLedgerSourceType source = OwnerLedgerSourceType.Booking, int day = 5, Guid? owner = null) =>
        new(owner ?? Owner, House, new DateOnly(2027, 1, day), type, source, amount, currency, false, booking);

    // Eight nights from 28 December to 5 January: four of them are in January, so half of every line of the stay.
    [Fact]
    public void Apportion_StayAcrossTheYear_CountsOnlyItsNightsInThePeriod()
    {
        var stays = new Dictionary<Guid, ReportStayNights> { [Stay] = new(new DateOnly(2026, 12, 28), new DateOnly(2027, 1, 5)) };

        var lines = ReportOwnerRules.Apportion(
            [
                Line(OwnerLedgerEntryType.BookingRevenue, 800m, Stay),
                Line(OwnerLedgerEntryType.AgencyCommission, -160m, Stay),
                Line(OwnerLedgerEntryType.OwnerExpense, -30m, source: OwnerLedgerSourceType.OwnerCharge),
                Line(OwnerLedgerEntryType.BookingRevenue, 500m, Guid.NewGuid()),
            ],
            stays,
            January);

        Assert.Equal([400m, -80m, -30m], lines.Select(l => l.Amount));
        Assert.Equal(290m, ReportOwnerRules.SharesOf(lines, "EUR").Single().Net);
    }

    [Fact]
    public void Apportion_LineOfAnotherMonth_IsLeftOut()
    {
        var line = Line(OwnerLedgerEntryType.OwnerExpense, -30m, source: OwnerLedgerSourceType.OwnerCharge) with { Day = new DateOnly(2027, 2, 1) };

        Assert.Empty(ReportOwnerRules.Apportion([line], new Dictionary<Guid, ReportStayNights>(), January));
    }

    [Fact]
    public void FiguresOf_TransfersAndWithholding_AreNotPartOfTheDue()
    {
        var figures = ReportOwnerRules.FiguresOf(
            [
                Line(OwnerLedgerEntryType.BookingRevenue, 1000m),
                Line(OwnerLedgerEntryType.ChannelFee, -150m),
                Line(OwnerLedgerEntryType.AgencyCommission, -200m),
                Line(OwnerLedgerEntryType.AgencyVat, -44m),
                Line(OwnerLedgerEntryType.OwnerCharge, -60m, source: OwnerLedgerSourceType.CleaningRequest),
                Line(OwnerLedgerEntryType.Withholding, -210m),
                Line(OwnerLedgerEntryType.OwnerPayment, -300m),
                Line(OwnerLedgerEntryType.ChannelFeeBorneByAgency, -10m),
            ],
            "EUR",
            [new ReportOwnerUse(House, 4)],
            new Dictionary<Guid, decimal?> { [House] = 120m });

        Assert.Equal(1000m, figures.Revenue);
        Assert.Equal(546m, figures.Due);
        Assert.Equal(0.546m, figures.DueShare);
        Assert.Equal((4, (decimal?)480m), (figures.OwnNights, figures.OwnNightsValue));
    }

    [Fact]
    public void FiguresOf_FrancsAndEuros_AreNeverAddedUp()
    {
        ReportOwnerLedgerLine[] lines = [Line(OwnerLedgerEntryType.BookingRevenue, 1000m), Line(OwnerLedgerEntryType.BookingRevenue, 700m, currency: "CHF")];
        var none = new Dictionary<Guid, decimal?>();

        Assert.Equal(1000m, ReportOwnerRules.FiguresOf(lines, "EUR", [], none).Revenue);
        Assert.Equal(700m, ReportOwnerRules.FiguresOf(lines, "CHF", [], none).Revenue);
    }

    [Fact]
    public void SharesOf_CleaningChargedToTheOwner_IsRecovered()
    {
        var share = ReportOwnerRules.SharesOf(
            [
                Line(OwnerLedgerEntryType.OwnerCharge, -60m, source: OwnerLedgerSourceType.CleaningRequest),
                Line(OwnerLedgerEntryType.OwnerCharge, -25m, source: OwnerLedgerSourceType.MandateFlatFee),
                Line(OwnerLedgerEntryType.OwnerExpense, -90m, source: OwnerLedgerSourceType.InterventionRequest),
            ],
            "EUR").Single();

        Assert.Equal(85m, share.CleaningRecharged);
        Assert.Equal(-175m, share.Net);
    }

    [Fact]
    public void RowsOf_TwoOwners_ShowsTheMonthlyAverageAndTheYearBefore()
    {
        var other = Guid.NewGuid();
        var rows = ReportOwnerRules.RowsOf(
            [Line(OwnerLedgerEntryType.BookingRevenue, 1200m), Line(OwnerLedgerEntryType.BookingRevenue, 300m, owner: other)],
            [Line(OwnerLedgerEntryType.BookingRevenue, 1000m)],
            "EUR",
            new ReportPeriod(new DateOnly(2027, 1, 1), new DateOnly(2027, 3, 31)),
            new Dictionary<Guid, (string?, bool)> { [Owner] = ("Anna Prova", false), [other] = (null, true) });

        Assert.Equal((400m, 1000m), (rows[0].DuePerMonth, rows[0].PreviousDue!.Value));
        Assert.Equal((100m, null, true), (rows[1].DuePerMonth, rows[1].PreviousDue, rows[1].Anonymized));
    }
}
