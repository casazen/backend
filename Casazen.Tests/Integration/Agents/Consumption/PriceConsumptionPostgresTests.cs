using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Services;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Agents.Management;
using Casazen.Tests.Integration.Postgres;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents.Consumption;

/// <summary>What a change of prices asked in words spends at the AI, from the request to the calendar.</summary>
[Collection(ManagementCollection.Name)]
public sealed class PriceConsumptionPostgresTests(ManagementWorld world, ITestOutputHelper output) : ManagementTestBase(world)
{
    [PostgresFact]
    public async Task PriceChange_StaysWithinItsCeiling()
    {
        var host = await HostAsync();
        await InDbAsync(async db =>
        {
            foreach (var name in new[] { "Casa Mare TEST", "Casa Lago TEST", "Casa Bosco TEST" })
            {
                db.Properties.Add(new Property
                {
                    OrgId = host.OrgId,
                    OwnerId = host.UserId,
                    Name = name,
                    Address = $"Via di Prova {Guid.NewGuid():N}",
                    City = "Roma",
                    PostalCode = "00184",
                    Bedrooms = 1,
                    Bathrooms = 1,
                    MaxGuests = 4,
                    NightlyRate = 100m,
                    IsActive = true,
                    CreatedAt = Now,
                    UpdatedAt = Now,
                });
            }

            await db.SaveChangesAsync();
        });

        var work = await AskAsync(
            host, AgentSpecialistKeys.Prices, "Alza del 10% i prezzi dal 2027-07-05 al 2027-07-11 a Casa Mare TEST", new PersonPlan().Says(PricingApplyTool.Name, PersonPlan.Yes));

        Assert.True(work.Run.Status == AgentRunStatus.Done && work.Did(PricingApplyTool.Name), work.Story);
        World.Meter.Of("cambio dei prezzi", host.OrgId).StaysWithin(3, 11_900, output);
    }
}
