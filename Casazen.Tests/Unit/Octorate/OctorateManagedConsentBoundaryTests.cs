using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateManagedConsentBoundaryTests
{
    [Fact]
    public async Task PendingAccommodationIsVisibleOnlyForItsPreparationAndExistingAssignmentsRemainIsolated()
    {
        var org = Guid.NewGuid();
        var master = Guid.NewGuid();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var connection = new OctorateConnection
        {
            OrgId = org,
            Environment = OctorateEnvironment.Test,
            UsesMasterAccount = true,
            HasManagedConsent = true,
            Status = OctorateConnectionStatus.Connected,
        };
        db.OctorateConnections.Add(connection);
        var property = new Property { OrgId = org, Name = "Sample", Address = "Test" };
        db.Properties.Add(property);
        db.OctoratePreparations.Add(new OctoratePreparation
        {
            OrgId = org,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            AccommodationId = "pending",
            Status = OctoratePreparationStatus.WaitingForLicense,
        });
        db.OctorateListingMappings.Add(new OctorateListingMapping
        {
            ConnectionId = connection.Id,
            OrgId = org,
            PropertyId = property.Id,
            OctorateAccommodationId = "assigned",
            Status = OctorateMappingStatus.Confirmed,
        });
        await db.SaveChangesAsync();
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(e => e.EnvironmentName).Returns("Staging");
        var scope = new OctorateOrgScope(Mock.Of<ITenantContext>());
        var boundary = new OctorateMasterBoundary(db, Options.Create(new OctorateOptions { MasterOrganizationId = master }), host.Object, scope);
        Task<Guid> Permit(HttpMethod method, string path) =>
            boundary.AuthorizeAsync(org, method, new Uri("https://octorate.example/connect/rest/" + path), default);

        using (scope.Use(org))
        {
            Assert.Equal(new[] { "assigned" }, await boundary.AssignedAsync(org, default));
            Assert.Equal(org, await Permit(HttpMethod.Get, "v1/accommodation/assigned"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Get, "v1/accommodation/pending"));
            using (scope.UsePreparation(org, "pending"))
            {
                Assert.Equal(org, await Permit(HttpMethod.Get, "v1/accommodation/pending?fields=license"));
                Assert.Equal(org, await Permit(HttpMethod.Get, "v3/roomrates/pending"));
                Assert.Equal(org, await Permit(HttpMethod.Post, "v3/roomrates/pending"));
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Get, "v1/accommodation/assigned"));
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Post, "v1/accommodation/pending"));
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Get, "v1/reservation/pending"));
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Get, "v1/accommodation?page=1"));
                using (scope.Use(org))
                    await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Get, "v1/accommodation/pending"));
            }
            using (scope.UsePreparation(org, "absent"))
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Get, "v1/accommodation/absent"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit(HttpMethod.Get, "v3/roomrates/pending"));
        }
    }
}
