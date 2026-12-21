using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Settlement;
using Xunit;

namespace Casazen.Tests.Unit.Settlement;

public class OwnerSettlementRulesTests
{
    private static readonly DateOnly Arrival = new(2026, 10, 19);
    private static readonly DateOnly Departure = new(2026, 10, 22);

    private static SettlementStay Stay(SettlementChannel channel, decimal gross, decimal commission = 0m, decimal cleaning = 0m) =>
        new(channel, Arrival, Departure, Arrival.AddDays(-30), 2, gross, cleaning, commission);

    private static PropertySettlementRule ItalianRule(decimal percent = 30.5m, decimal commissionVat = 22m) => new()
    {
        Channels = SettlementChannels.Format([SettlementChannel.BookingCom, SettlementChannel.MarriottHv]),
        ValidFrom = new DateOnly(2025, 5, 1),
        ManagerPercent = percent,
        PercentBase = ManagerPercentBase.StayOnly,
        DeductChannelCommission = true,
        CommissionsBorneBy = SettlementParty.PropertyManager,
        CleaningIn = SettlementDocumentTarget.Owner,
        CommissionsIn = SettlementDocumentTarget.PropertyManager,
        ChannelCommissionVatPercent = commissionVat,
    };

    private static OwnerPercentCharge Charge(string description, decimal percent, bool includesVat, int order, params SettlementChannel[] channels) => new()
    {
        Description = description,
        Percent = percent,
        OnStay = true,
        OnCommissions = true,
        VatPercent = 8.1m,
        PercentIncludesVat = includesVat,
        Channels = SettlementChannels.Format(channels),
        ValidFrom = new DateOnly(2026, 1, 30),
        SortOrder = order,
    };

    [Fact]
    public void RuleFor_PriorityAndDuration_ApplyFeeLimitsToEligibleStaysOnly()
    {
        var standard = ItalianRule();
        var special = ItalianRule(19.1037m);
        special.Priority = 5;
        special.MinNights = 3;
        special.MaxNights = 7;
        special.MinimumFee = 35m;
        special.MaximumFee = 100m;
        var stay = Stay(SettlementChannel.BookingCom, 200m);
        Assert.Same(special, OwnerSettlementRules.RuleFor([standard, special], stay));
        Assert.Same(standard, OwnerSettlementRules.RuleFor([standard, special], stay with { Departure = Arrival.AddDays(8) }));
        Assert.Same(standard, OwnerSettlementRules.RuleFor([standard, special], stay with { Departure = Arrival.AddDays(2) }));
        Assert.Equal(38.21m, OwnerSettlementRules.Split(special, stay, []).ManagerCommission);
        Assert.Equal(35m, OwnerSettlementRules.Split(special, stay with { Gross = 100m }, []).ManagerCommission);
        Assert.Equal(100m, OwnerSettlementRules.Split(special, stay with { Gross = 1000m }, []).ManagerCommission);
        Assert.Equal(0m, OwnerSettlementRules.Split(special, stay with { Gross = 0m }, []).ManagerCommission);
    }

    [Fact]
    public void RuleFor_SamePriorityAndStart_UsesTheFirstConfiguredRowBeforeAndAfterPersistence()
    {
        var first = ItalianRule(0m);
        var second = ItalianRule(30m);
        second.SortOrder = 1;
        var stay = Stay(SettlementChannel.BookingCom, 200m);
        Assert.Same(first, OwnerSettlementRules.RuleFor([second, first], stay));
        first.Id = Guid.NewGuid();
        second.Id = Guid.NewGuid();
        Assert.Same(first, OwnerSettlementRules.RuleFor([first, second], stay));
    }

    [Fact]
    public void PercentChargeOf_FixedAmountIsSharedInProportionToOwnership()
    {
        var charge = Charge("Servizio", 0m, true, 1, SettlementChannel.Pms);
        charge.AmountPerBooking = 20m;
        Assert.Equal(5m, OwnerSettlementRules.PercentChargeOf(charge, 0m, 0.25m)!.Total);
        Assert.Equal(15m, OwnerSettlementRules.PercentChargeOf(charge, 0m, 0.75m)!.Total);
    }

    [Fact]
    public void PercentChargeBases_DifferentPolicies_UseTheSelectedResidual()
    {
        var portal = Charge("Portale", 16m, false, 1, SettlementChannel.Pms);
        portal.AmountPerBooking = 2m;
        var manager = Charge("Gestione", 19.1037m, false, 2, SettlementChannel.Pms);
        var stay = Stay(SettlementChannel.Pms, 1000m);
        Assert.Equal(840m, OwnerSettlementRules.PercentChargeBases([portal, manager], stay)[1].Base);
        manager.Basis = PercentChargeBasis.Independent;
        Assert.Equal(1000m, OwnerSettlementRules.PercentChargeBases([portal, manager], stay)[1].Base);
        manager.Basis = PercentChargeBasis.PreviousTotal;
        Assert.Equal(824.878m, OwnerSettlementRules.PercentChargeBases([portal, manager], stay)[1].Base);
        portal.PercentIncludesVat = true;
        Assert.Equal(838m, OwnerSettlementRules.PercentChargeBases([portal, manager], stay)[1].Base);
    }

    [Fact]
    public void Split_ManagerPercentOnTheStayNetOfTheCommissionWithItsVat_LeavesTheOwnerTheRest()
    {
        var outcome = OwnerSettlementRules.Split(ItalianRule(), Stay(SettlementChannel.BookingCom, 1000m, commission: 150m), []);

        Assert.Equal(1000m, outcome.OwnerGross);
        Assert.Equal(183m, outcome.OwnerChannelCommission);
        Assert.Equal(817m, outcome.PercentBase);
        Assert.Equal(249.18m, outcome.ManagerCommission);
        Assert.Equal(567.82m, outcome.OwnerShare);
    }

    [Fact]
    public void Split_ACleaningItemNetOfTheCommission_LeavesThePercentOnThe817PerCentOfTheStay()
    {
        var item = new PropertyBookingRevenueItem
        {
            Name = "Pulizia",
            Amount = 73.53m,
            IncludeIn = SettlementParty.PropertyManager,
            Channels = SettlementChannels.Format([SettlementChannel.BookingCom]),
            ValidFrom = new DateOnly(2024, 3, 24),
        };

        var outcome = OwnerSettlementRules.Split(ItalianRule(), Stay(SettlementChannel.BookingCom, 590m, commission: 88.5m), [item]);

        Assert.Equal(516.47m, outcome.OwnerGross);
        Assert.Equal(408.50m, outcome.PercentBase);
        Assert.Single(outcome.Items);
    }

    [Fact]
    public void Split_WithholdingExcludingTheCommissions_IsOnTheOwnersShare()
    {
        var rule = ItalianRule();
        rule.WithholdingOnCommissions = SettlementTaxTreatment.Exclude;

        var outcome = OwnerSettlementRules.Split(rule, Stay(SettlementChannel.BookingCom, 1000m, commission: 150m), []);

        Assert.Equal(outcome.OwnerShare, outcome.WithholdingBase);
        Assert.Equal(1000m, OwnerSettlementRules.Split(ItalianRule(), Stay(SettlementChannel.BookingCom, 1000m, 150m), []).WithholdingBase);
    }

    [Fact]
    public void Split_CommissionsLeftOutOfTheOwnersAccount_AreNeverChargedToTheOwner()
    {
        var rule = new PropertySettlementRule
        {
            Channels = SettlementChannels.Format(SettlementChannels.All),
            ManagerPercent = 0m,
            DeductChannelCommission = false,
            CommissionsBorneBy = SettlementParty.Owner,
            CommissionsIn = SettlementDocumentTarget.None,
            CleaningIn = SettlementDocumentTarget.None,
        };

        var outcome = OwnerSettlementRules.Split(rule, Stay(SettlementChannel.Airbnb, 432.92m, commission: 70m), []);

        Assert.Equal(432.92m, outcome.OwnerShare);
        Assert.Equal(70m, outcome.ManagerChannelCommission);
    }

    [Fact]
    public void PercentCharges_TheSwissMonthOfTheExample_MatchTheInvoiceToTheCent()
    {
        var portalsOta = Charge("Commissioni Portali", 17.3m, includesVat: true, 1, SettlementChannel.Airbnb, SettlementChannel.BookingCom);
        var portalsDirect = Charge("Commissione Portali", 10m, includesVat: true, 1, SettlementChannel.Pms, SettlementChannel.BookingEngine);
        var manager = Charge("Commissioni gestione", 23.156m, includesVat: false, 2, SettlementChannels.All.ToArray());
        var charges = new[] { portalsOta, portalsDirect, manager };
        var stays = new[] { Stay(SettlementChannel.Airbnb, 432.92m), Stay(SettlementChannel.BookingEngine, 170m) };

        var bases = stays
            .SelectMany(s => OwnerSettlementRules.PercentChargeBases(OwnerSettlementRules.ChargesFor(charges, s), s))
            .GroupBy(b => b.Charge)
            .ToDictionary(g => g.Key, g => OwnerSettlementRules.PercentChargeOf(g.Key, g.Sum(b => b.Base), g.Count())!);

        Assert.Equal(74.90m, bases[portalsOta].Total);
        Assert.Equal(69.29m, bases[portalsOta].Taxable);
        Assert.Equal(17.00m, bases[portalsDirect].Total);
        Assert.Equal(15.73m, bases[portalsDirect].Taxable);
        Assert.Equal(119.93m, bases[manager].Taxable);
        Assert.Equal(129.64m, bases[manager].Total);
    }

    [Theory]
    [InlineData(BookingSource.Manual, null, SettlementChannel.Pms)]
    [InlineData(BookingSource.Direct, null, SettlementChannel.BookingEngine)]
    [InlineData(BookingSource.OtherChannel, "HomeToGo", SettlementChannel.HomeToGo)]
    [InlineData(BookingSource.OtherChannel, "Homes & Villas by Marriott", SettlementChannel.MarriottHv)]
    [InlineData(BookingSource.Agoda, null, SettlementChannel.Other)]
    public void Channels_OfABooking_AreTheOnesOfTheRows(BookingSource source, string? label, SettlementChannel expected) =>
        Assert.Equal(expected, SettlementChannels.Of(source, label));

    [Fact]
    public void RuleFor_TheMediumStayRowOfThePmsChannel_WinsOnlyInsideItsDates()
    {
        var general = new PropertySettlementRule { Channels = "Pms,Airbnb", ManagerPercent = 29.28m, ValidFrom = new DateOnly(2026, 2, 24), ValidTo = new DateOnly(2026, 10, 19) };
        var medium = new PropertySettlementRule { Channels = "Pms", ManagerPercent = 0m, ValidFrom = new DateOnly(2026, 10, 20), ValidTo = new DateOnly(2027, 3, 1) };
        var after = new PropertySettlementRule { Channels = "Pms,Airbnb", ManagerPercent = 29.28m, ValidFrom = new DateOnly(2027, 3, 2) };
        var stay = new SettlementStay(SettlementChannel.Pms, new DateOnly(2026, 10, 20), new DateOnly(2027, 3, 1), new DateOnly(2026, 9, 1), 2, 5000m, 0m, 0m);

        Assert.Same(medium, OwnerSettlementRules.RuleFor([general, medium, after], stay));
        Assert.Same(after, OwnerSettlementRules.RuleFor([general, medium, after], stay with { Departure = new DateOnly(2027, 3, 5) }));
    }

    [Theory]
    [InlineData("Milano", "IT", true)]
    [InlineData(" genova ", null, true)]
    [InlineData("Como", "IT", false)]
    [InlineData("Milano", "CH", false)]
    public void BookingComCity_OfTheList_TakesEighteenPercent(string city, string? country, bool expected) =>
        Assert.Equal(expected, OwnerSettlementRules.IsBookingComEighteenPercentCity(city, country));
}
