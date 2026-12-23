using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class HostServiceRequestReaderTests
{
    [Fact]
    public async Task OpenTotalsAsync_AddsTheGuaranteeToAPriceThatHasIt_AndLeavesOutWhatIsOver()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.SeedAsync(ServiceRequestStatus.Richiesto, r => { r.EstimatedAmountCents = 10_000; r.HostSurchargePercent = 10m; });
        await s.SeedAsync(ServiceRequestStatus.InCorso, r => r.EstimatedAmountCents = 5_000);
        await s.SeedAsync(ServiceRequestStatus.Annullato, r => r.EstimatedAmountCents = 70_000);
        await s.SeedAsync(ServiceRequestStatus.Richiesto, r => r.EstimatedAmountCents = null);
        var reader = new HostServiceRequestReader(s.Db, Options.Create(new ServiceRequestOptions()));

        var totals = await reader.OpenTotalsAsync(new HostScope(s.HostOrgId), new HostServiceRequestQuery());

        Assert.Equal(new HostServiceRequestTotal("EUR", 16_000), Assert.Single(totals));
        Assert.Empty(await reader.OpenTotalsAsync(new HostScope(Guid.NewGuid()), new HostServiceRequestQuery()));
    }
}
