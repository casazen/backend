using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Agents.Services.Portals;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Portals;

public class PortalRegionsTests
{
    private static readonly Property[] Houses =
    [
        new() { Name = "Como", RegionCode = "LOM" }, new() { Name = "Bologna", RegionCode = "EMR" }, new() { Name = "Senza comune" },
    ];

    [Theory]
    [InlineData("03", "Como")]
    [InlineData("08", "Bologna")]
    [InlineData("99", "")]
    [InlineData("", "Como,Bologna,Senza comune")]
    public void InRegionsOf_ReadsTheNumberOfTheRegion(string region, string expected)
    {
        var card = new PortalCard { Regions = region.Length == 0 ? [] : [region] };

        Assert.Equal(expected, string.Join(',', Houses.AsQueryable().InRegionsOf(card).Select(house => house.Name)));
    }
}
