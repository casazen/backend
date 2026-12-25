using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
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

    [Fact]
    public async Task DescribeAsync_WithTheAgents_SaysWhichJobOpenedTheRequest()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var request = await s.SeedAsync(ServiceRequestStatus.Richiesto);
        var byHand = await s.SeedAsync(ServiceRequestStatus.Richiesto);
        var job = Guid.NewGuid();
        s.Db.AgentToolExecutions.AddRange(
            Write(s.HostOrgId, Guid.NewGuid(), Guid.NewGuid(), request.CreatedAt),
            // It found the request already there: it did not open it.
            Write(s.HostOrgId, Guid.NewGuid(), request.Id, request.CreatedAt.AddHours(1)),
            Write(s.HostOrgId, job, request.Id, request.CreatedAt));
        await s.Db.SaveChangesAsync();

        var with = await ReaderOf(new TestFeatureFlags(FeatureFlags.AgentEngine)).DescribeAsync(s.HostOrgId, [request, byHand]);
        var without = await ReaderOf(new TestFeatureFlags()).DescribeAsync(s.HostOrgId, [request, byHand]);

        Assert.Equal((job, null), (with[request.Id].AgentRunId, with[byHand.Id].AgentRunId));
        Assert.All(without.Values, extras => Assert.Null(extras.AgentRunId));

        HostServiceRequestReader ReaderOf(IFeatureFlags features) => new(s.Db, Options.Create(new ServiceRequestOptions()), features: features);
    }

    private static AgentToolExecution Write(Guid orgId, Guid runId, Guid requestId, DateTime at) => new()
    {
        OrgId = orgId,
        RunId = runId,
        Key = Guid.NewGuid().ToString("N"),
        Tool = "supplier.request",
        Outcome = AgentStepOutcome.Ok,
        StartedAt = at.AddSeconds(-1),
        CompletedAt = at.AddSeconds(1),
        ResultJson = AgentJson.Serialize(new { output = new { serviceRequestId = requestId, amount = 50 } }),
    };
}
