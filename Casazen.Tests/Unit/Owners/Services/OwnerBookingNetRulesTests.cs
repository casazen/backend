using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Services;
using Xunit;

namespace Casazen.Tests.Unit.Owners.Services;

public class OwnerBookingNetRulesTests
{
    [Fact]
    public void Cascade_GroupsTheLedgerTypes_AndAddsTheSubtotals()
    {
        var lines = OwnerBookingNetRules.Cascade(
        [
            (OwnerLedgerEntryType.BookingRevenue, 1050m),
            (OwnerLedgerEntryType.ChannelFee, -186m),
            (OwnerLedgerEntryType.AgencyCommission, -141.64m),
            (OwnerLedgerEntryType.AgencyVat, -31.16m),
            (OwnerLedgerEntryType.OwnerCharge, -40m),
            (OwnerLedgerEntryType.OwnerExpense, -20m),
            (OwnerLedgerEntryType.Withholding, -50m),
            (OwnerLedgerEntryType.OwnerPayment, -500m),
            (OwnerLedgerEntryType.ChannelFeeBorneByAgency, 186m),
        ]);

        Assert.Equal(
            [OwnerNetLineKind.Stay, OwnerNetLineKind.ChannelCommission, OwnerNetLineKind.Base, OwnerNetLineKind.AgencyCommission, OwnerNetLineKind.Costs, OwnerNetLineKind.Net],
            lines.Select(l => l.Kind));
        Assert.Equal([1050m, -186m, 864m, -172.80m, -60m, 631.20m], lines.Select(l => l.Amount));
        Assert.Equal([false, false, true, false, false, true], lines.Select(l => l.Subtotal));
        Assert.Equal(631.20m, OwnerBookingNetRules.NetOf(lines));
    }

    [Fact]
    public void Cascade_WithoutEntries_IsAllZero()
    {
        var lines = OwnerBookingNetRules.Cascade([]);

        Assert.All(lines, l => Assert.Equal(0m, l.Amount));
    }

    [Theory]
    [InlineData(OwnerLedgerEntryType.Withholding)]
    [InlineData(OwnerLedgerEntryType.OwnerPayment)]
    [InlineData(OwnerLedgerEntryType.AgencyPayment)]
    [InlineData(OwnerLedgerEntryType.Correction)]
    [InlineData(OwnerLedgerEntryType.ChannelFeeBorneByAgency)]
    public void KindOf_LeavesOutWhatIsNotPartOfTheStay(OwnerLedgerEntryType type) =>
        Assert.Null(OwnerBookingNetRules.KindOf(type));

    [Theory]
    [InlineData("2026-12-10", "2026-12-14", "2026-12-01", "2026-12-31", 4)]
    [InlineData("2026-11-28", "2026-12-03", "2026-12-01", "2026-12-31", 2)]
    [InlineData("2026-12-30", "2027-01-04", "2026-12-01", "2026-12-31", 2)]
    [InlineData("2026-11-01", "2026-11-05", "2026-12-01", "2026-12-31", 0)]
    public void NightsWithin_CountsOnlyTheNightsOfThePeriod(string arrival, string departure, string from, string to, int expected) =>
        Assert.Equal(expected, OwnerBookingNetRules.NightsWithin(DateOnly.Parse(arrival), DateOnly.Parse(departure), DateOnly.Parse(from), DateOnly.Parse(to)));
}
