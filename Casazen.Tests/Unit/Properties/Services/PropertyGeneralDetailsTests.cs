using Casazen.Core.Exceptions;
using Casazen.Core.Properties.Services;
using Xunit;

namespace Casazen.Tests.Unit.Properties.Services;

public class PropertyGeneralDetailsTests
{
    [Theory]
    [InlineData(" 015146-cni-00123 ", "015146-CNI-00123")]
    [InlineData("cir 097 042", "CIR097042")]
    [InlineData("IT058091C27G5FFZDZ", "IT058091C27G5FFZDZ")]
    public void NormalizeRegionalCode_ValidText_IsCompactedAndUpperCase(string input, string expected)
    {
        Assert.Equal(expected, PropertyGeneralDetails.NormalizeRegionalCode(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeRegionalCode_Blank_ClearsIt(string? input)
    {
        Assert.Null(PropertyGeneralDetails.NormalizeRegionalCode(input));
    }

    [Theory]
    [InlineData("-015146")]
    [InlineData("015146<script>")]
    [InlineData("ÀBC123")]
    [InlineData("A12345678901234567890123456789012345678901")]
    public void NormalizeRegionalCode_InvalidCharactersOrTooLong_IsRefused(string input)
    {
        var error = Assert.Throws<DomainRuleException>(() => PropertyGeneralDetails.NormalizeRegionalCode(input));
        Assert.Equal(PropertyGeneralDetails.RegionalCodeInvalidCode, error.Code);
    }

    [Theory]
    [InlineData(4, 2, 1)]
    [InlineData(4, 4, 4)]
    [InlineData(4, null, 2)]
    [InlineData(4, 3, null)]
    [InlineData(0, null, null)]
    public void EnsureOccupancy_WithinTheMaximumGuests_Passes(int max, int? standard, int? minimum)
    {
        PropertyGeneralDetails.EnsureOccupancy(max, standard, minimum);
    }

    [Theory]
    [InlineData(4, 5, null, PropertyGeneralDetails.StandardOccupancyInvalidCode)]
    [InlineData(4, 0, null, PropertyGeneralDetails.StandardOccupancyInvalidCode)]
    [InlineData(4, 2, 3, PropertyGeneralDetails.MinimumOccupancyInvalidCode)]
    [InlineData(4, null, 5, PropertyGeneralDetails.MinimumOccupancyInvalidCode)]
    [InlineData(4, null, 0, PropertyGeneralDetails.MinimumOccupancyInvalidCode)]
    public void EnsureOccupancy_OutsideTheRule_IsRefusedWithItsCode(int max, int? standard, int? minimum, string code)
    {
        var error = Assert.Throws<DomainRuleException>(() => PropertyGeneralDetails.EnsureOccupancy(max, standard, minimum));
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void EnsureLateArrival_NotAfterTheEndOfCheckIn_IsRefused()
    {
        var error = Assert.Throws<DomainRuleException>(
            () => PropertyGeneralDetails.EnsureLateArrival(new TimeOnly(20, 0), new TimeOnly(20, 0)));
        Assert.Equal(PropertyGeneralDetails.LateArrivalInvalidCode, error.Code);
    }

    [Fact]
    public void EnsureLateArrival_AfterTheEndOfCheckIn_OrWithoutIt_Passes()
    {
        PropertyGeneralDetails.EnsureLateArrival(new TimeOnly(20, 0), new TimeOnly(22, 0));
        PropertyGeneralDetails.EnsureLateArrival(null, new TimeOnly(9, 0));
        PropertyGeneralDetails.EnsureLateArrival(new TimeOnly(20, 0), null);
    }

    [Fact]
    public void EffectiveLateArrival_OwnTimeWins_ElseTheAgencyOneWhenItEndsCheckInLater()
    {
        Assert.Equal(
            new PropertyTimeValue(new TimeOnly(21, 0), PropertyTimeSource.Property),
            PropertyGeneralDetails.EffectiveLateArrival(new TimeOnly(21, 0), new TimeOnly(23, 0), new TimeOnly(20, 0)));
        Assert.Equal(
            new PropertyTimeValue(new TimeOnly(23, 0), PropertyTimeSource.Agency),
            PropertyGeneralDetails.EffectiveLateArrival(null, new TimeOnly(23, 0), new TimeOnly(20, 0)));
        Assert.Equal(
            new PropertyTimeValue(new TimeOnly(23, 0), PropertyTimeSource.Agency),
            PropertyGeneralDetails.EffectiveLateArrival(null, new TimeOnly(23, 0), null));
        Assert.Equal(
            new PropertyTimeValue(null, PropertyTimeSource.Agency),
            PropertyGeneralDetails.EffectiveLateArrival(null, new TimeOnly(19, 0), new TimeOnly(20, 0)));
        Assert.Equal(new PropertyTimeValue(null, PropertyTimeSource.Agency), PropertyGeneralDetails.EffectiveLateArrival(null, null, null));
    }
}
