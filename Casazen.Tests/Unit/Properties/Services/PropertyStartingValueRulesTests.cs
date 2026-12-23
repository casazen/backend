using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Properties.Services;

public class PropertyStartingValueRulesTests
{
    private static readonly PropertyCreationInput NothingSent = new(false, false, false);

    private static readonly PropertyStartingValues Values = new()
    {
        CheckInFrom = new TimeOnly(15, 0),
        CheckOutBy = new TimeOnly(10, 0),
        DamageDeposit = 200m,
        CleaningFee = 60m,
        CancellationPolicyId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        MinNights = 2,
        WeekendSurchargePercent = 10m,
        WeeklyDiscountPercent = 5m,
        MonthlyDiscountPercent = 15m,
        PetFee = 30m,
        ExtraGuestFeePerNight = 15m,
    };

    [Fact]
    public void Apply_SwissHouse_TakesNoAmountInEuro()
    {
        var property = new Property { Country = "CH" };

        var discounts = PropertyStartingValueRules.Apply(property, NothingSent, Values);

        Assert.Equal((0m, 0m, null, null), (property.DamageDeposit, property.CleaningFee, property.PetFee, property.ExtraGuestFeePerNight));
        Assert.Equal((2, 10m), (property.MinNights, property.WeekendSurchargePercent));
        Assert.Equal([new StayDiscountTier(7, 5m), new StayDiscountTier(28, 15m)], discounts);
    }

    [Fact]
    public void Apply_PetFee_IsForTheStay_AndTheOneOfTheRequestKeepsItsUnit()
    {
        var bare = new Property();
        var own = new Property { PetFee = 8m, PetFeeUnit = PetFeeUnit.PerNight };

        PropertyStartingValueRules.Apply(bare, NothingSent, Values);
        PropertyStartingValueRules.Apply(own, NothingSent, Values);

        Assert.Equal((30m, PetFeeUnit.PerStay), (bare.PetFee, bare.PetFeeUnit));
        Assert.Equal((8m, PetFeeUnit.PerNight), (own.PetFee, own.PetFeeUnit));
    }

    [Fact]
    public void Apply_OwnCancellationTermsOrAnEarlierLatestArrival_KeepTheRequest()
    {
        var property = new Property { CancellationFullRefundHours = 48, CheckInTo = new TimeOnly(14, 0) };

        PropertyStartingValueRules.Apply(property, NothingSent, Values);

        Assert.Null(property.CancellationPolicyId);
        Assert.Null(property.CheckInFrom);
    }

    [Theory]
    [InlineData("checkInFrom", "15:00:00", "15:00")]
    [InlineData("cleaningFee", " 60.50 ", "60.5")]
    [InlineData("cleaningFee", null, "0")]
    [InlineData("petFee", "", null)]
    [InlineData("weeklyDiscountPercent", "7.00", "7")]
    public void Normalize_WritesTheValueInOneForm(string field, string? value, string? expected) =>
        Assert.Equal(expected, PropertyBulkField.Of(field).Normalize(value));

    [Theory]
    [InlineData("checkInFrom", "9")]
    [InlineData("petFee", "-1")]
    [InlineData("petFee", "1,5")]
    [InlineData("monthlyDiscountPercent", "0")]
    [InlineData("cancellationPolicyId", "abc")]
    public void Normalize_InvalidValue_Throws(string field, string value) =>
        Assert.Equal(PropertyBulkField.ValueInvalidCode, Assert.Throws<DomainRuleException>(() => PropertyBulkField.Of(field).Normalize(value)).Code);

    [Fact]
    public void Of_NameInAnotherCaseOrUnknown_Throws() =>
        Assert.Equal(PropertyBulkField.FieldUnknownCode, Assert.Throws<DomainRuleException>(() => PropertyBulkField.Of("CleaningFee")).Code);
}
