using Casazen.Core.DTOs;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// The position of a property as the public maps use it (DB-03): the one the host gave, to about a kilometre; for a host who gave none
/// (<c>0, 0</c> = "not set"), the centre of the comune of the property; nothing invented otherwise.
/// </summary>
public class PublicPropertyPositionTests
{
    [Fact]
    public void Of_NoPositionAndAKnownComune_IsTheCentreOfTheComuneToAboutAKilometre()
    {
        var (latitude, longitude) = PublicPropertyPosition.Of(0m, 0m, "013075");

        Assert.Equal(45.81m, latitude);
        Assert.Equal(9.09m, longitude);
    }

    [Fact]
    public void Of_APositionOfTheHost_IsTheirsToAboutAKilometreWhateverTheComuneSays()
    {
        var (latitude, longitude) = PublicPropertyPosition.Of(45.464211m, 9.191383m, "013075");

        Assert.Equal(45.46m, latitude);
        Assert.Equal(9.19m, longitude);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("999999")]
    public void Of_NoPositionAndNoKnownComune_StaysZeroZero(string? comuneIstatCode)
    {
        var (latitude, longitude) = PublicPropertyPosition.Of(0m, 0m, comuneIstatCode);

        Assert.Equal(0m, latitude);
        Assert.Equal(0m, longitude);
    }

    [Theory]
    [InlineData(0, 9.1)]
    [InlineData(51.48, 0)]
    public void Of_OnlyOneOfTheTwoIsZero_IsARealPositionAndIsKept(double latitude, double longitude)
    {
        var (shownLatitude, shownLongitude) = PublicPropertyPosition.Of((decimal)latitude, (decimal)longitude, "013075");

        Assert.Equal((decimal)latitude, shownLatitude);
        Assert.Equal((decimal)longitude, shownLongitude);
    }

    [Fact]
    public void Exact_APositionOfTheHost_IsGivenAsStored()
    {
        var position = PublicPropertyPosition.Exact(45.464211m, 9.191383m);

        Assert.Equal(new PublicExactPosition(45.464211m, 9.191383m), position);
    }

    [Fact]
    public void Exact_NoPositionOfTheHost_IsNullAndNeverTheCentreOfTheComune()
    {
        Assert.Null(PublicPropertyPosition.Exact(0m, 0m));
    }

    [Theory]
    [InlineData(0, 9.1)]
    [InlineData(51.48, 0)]
    public void Exact_OnlyOneOfTheTwoIsZero_IsARealPosition(double latitude, double longitude)
    {
        Assert.Equal(new PublicExactPosition((decimal)latitude, (decimal)longitude), PublicPropertyPosition.Exact((decimal)latitude, (decimal)longitude));
    }
}
