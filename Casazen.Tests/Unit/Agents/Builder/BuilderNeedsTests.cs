using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderNeedsTests
{
    [Theory]
    [InlineData("cleaning.find_window", true)]
    [InlineData("guide.status", true)]
    [InlineData("bookings.arrivals", false)]
    [InlineData("supplier.requests", false)]
    public void Requires_SaysWhetherTheFunctionWantsAHouseOrAStay(string name, bool requires) =>
        Assert.Equal(requires, BuilderNeeds.Requires(BuilderWholeCatalog.Tools.Single(tool => tool.Name == name), "propertyId", "propertyIds", "bookingId"));
}
