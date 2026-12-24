using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Xunit;

namespace Casazen.Tests.Unit.ServiceRequests;

public class InterventionRatingRulesTests
{
    [Fact]
    public void CanRate_OnlyAJobThatIsDone() =>
        Assert.Equal(
            [ServiceRequestStatus.Completato, ServiceRequestStatus.Pagato],
            Enum.GetValues<ServiceRequestStatus>().Where(InterventionRatingRules.CanRate).Order());
}
