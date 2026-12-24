using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Reports;

public class ReportMarginRulesTests
{
    private static readonly Guid Ulivo = Guid.NewGuid();
    private static readonly Guid Torretta = Guid.NewGuid();
    private static readonly Dictionary<Guid, string> Properties = new() { [Ulivo] = "Villa Ulivo", [Torretta] = "Torretta" };

    // Villa Ulivo: 1000 of revenue, 150 to the channel, 80 of cleaning, 200 of plumber, 500 to the owner. What stays is 1000-150-280-500 = 70.
    private static ReportMarginFacts Facts(params ReportMarginCost[] more) => new(
        [
            new ReportMarginStay(Ulivo, 1000m, 60m, 150m, false),
            new ReportMarginStay(Torretta, 400m, 0m, 0m, true),
        ],
        [Cost(Ulivo, ServiceCategories.Cleaning, 80m), Cost(Ulivo, ServiceCategories.Plumbing, 200m), .. more],
        [new ReportMarginOwnerShare(Ulivo, 500m, 12m)],
        null,
        "EUR");

    private static ReportMarginCost Cost(Guid property, string category, decimal? amount, string currency = "EUR", int day = 1) =>
        new(Guid.NewGuid(), property, new DateOnly(2026, 5, day), category, category, "Fornitore TEST", amount, currency);

    [Fact]
    public void TotalOf_StaysCostsAndOwners_LeavesTheAgencyWhatIsLeft()
    {
        var total = ReportMarginRules.TotalOf(Facts(), 2, ownersHidden: false);

        Assert.Equal(1400m, total.Amounts.Revenue);
        Assert.Equal(150m, total.Amounts.ChannelCosts);
        Assert.Equal(280m, total.Amounts.ServiceCosts);
        Assert.Equal(500m, total.Amounts.ToOwners);
        Assert.Equal(470m, total.Amounts.ToAgency);
        Assert.Equal(0.3357m, total.Amounts.Margin);
        Assert.Equal(235m, total.AgencyPerProperty);
        Assert.Equal(140m, total.ServiceCostPerStay);
        Assert.Equal(0.9m, total.CleaningRecovered);
        Assert.Equal((1, 200m), (total.ExtraordinaryCount, total.ExtraordinaryAmount));
    }

    [Fact]
    public void TotalOf_OwnersHidden_SaysNothingOfOwnersNorOfTheMargin()
    {
        var total = ReportMarginRules.TotalOf(Facts(), 2, ownersHidden: true);

        Assert.Equal(1400m, total.Amounts.Revenue);
        Assert.Null(total.Amounts.ToOwners);
        Assert.Null(total.Amounts.ToAgency);
        Assert.Null(total.Amounts.Margin);
        Assert.Null(total.AgencyPerProperty);
        Assert.Null(total.CleaningRecovered);
    }

    [Fact]
    public void TotalOf_CostInAnotherCurrency_IsLeftOutAndCounted()
    {
        var facts = Facts(Cost(Ulivo, ServiceCategories.Plumbing, 999m, "CHF"), Cost(Ulivo, ServiceCategories.Cleaning, null));

        Assert.Equal(280m, ReportMarginRules.TotalOf(facts, 2, false).Amounts.ServiceCosts);
        Assert.Equal(new ReportMarginGaps(0, 1, 1, 1), ReportMarginRules.GapsOf(facts));
    }

    [Fact]
    public void TotalOf_RecoveredMoreThanSpent_StopsAtTheWhole()
    {
        var facts = Facts() with { Owners = [new ReportMarginOwnerShare(Ulivo, 500m, 400m)] };

        Assert.Equal(1m, ReportMarginRules.TotalOf(facts, 2, false).CleaningRecovered);
    }

    [Fact]
    public void RowsOf_PropertyWithoutMoney_KeepsItsRowWithoutAMargin()
    {
        var empty = Guid.NewGuid();
        var rows = ReportMarginRules.RowsOf(Facts(), new Dictionary<Guid, string>(Properties) { [empty] = "Vuota" }, false);

        Assert.Equal(["Villa Ulivo", "Torretta", "Vuota"], rows.Select(r => r.PropertyName));
        Assert.Equal(70m, rows[0].Amounts.ToAgency);
        Assert.Equal(0.07m, rows[0].Amounts.Margin);
        Assert.Null(rows[2].Amounts.Margin);
    }

    [Fact]
    public void TopCostsOf_ManyCosts_ShowsTheThreeDearestWithoutCleanings()
    {
        var facts = Facts(
            Cost(Ulivo, ServiceCategories.Maintenance, 890m),
            Cost(Torretta, ServiceCategories.Electrical, 420m),
            Cost(Torretta, ServiceCategories.Gardening, 90m),
            Cost(Torretta, ServiceCategories.Cleaning, 5000m));

        Assert.Equal([890m, 420m, 200m], ReportMarginRules.TopCostsOf(facts, Properties).Select(c => c.Amount));
    }
}
