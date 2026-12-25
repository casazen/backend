using Casazen.Core.Agents;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Suggestions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class OperatorActionCatalogTests
{
    private static AutomationCoverageOfOrg Coverage(params string[] tools) => new(tools.ToHashSet(StringComparer.Ordinal), [], [], Mock.Of<IFeatureFlags>());

    [Fact]
    public void Payment_OfAFinishedJob_IsNotAskingForAnotherOne() =>
        Assert.All(OperatorActionCatalog.All, kind => Assert.False(kind.DoesTheSame("supplier.payment.prepare"), kind.Code));

    [Theory]
    [InlineData("supplier.request", true)]
    [InlineData("supplier.payment.prepare", false)]
    [InlineData("pricing.apply", false)]
    public void CanDo_OnlyWithAToolThatDoesThatWork(string tool, bool can) =>
        Assert.Equal(can, Coverage(tool).CanDo(OperatorActionCatalog.Find(OperatorActionCodes.SupplierChoose)!));
}
