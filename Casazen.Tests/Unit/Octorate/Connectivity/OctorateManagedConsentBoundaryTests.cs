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
        async Task<Guid> Permit(HttpMethod method, string path) =>
            (await boundary.AuthorizeAsync(org, method, new Uri("https://octorate.example/connect/rest/" + path), default)).QuotaOrgId;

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

    [Fact]
    public async Task ProvisionedGrantsRemainBoundToTheirExistingPropertyBeforeAndAfterAssignment()
    {
        var org = Guid.NewGuid();
        var master = Guid.NewGuid();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(e => e.EnvironmentName).Returns("Staging");
        var scope = new OctorateOrgScope(Mock.Of<ITenantContext>());
        var boundary = new OctorateMasterBoundary(db, Options.Create(new OctorateOptions { MasterOrganizationId = master }), host.Object, scope);

        OctoratePreparation Add(Guid owner, string id, OctorateEnvironment environment = OctorateEnvironment.Test)
        {
            var property = new Property { OrgId = owner, Name = "Apartment", Address = "Sample" };
            db.Properties.Add(property);
            var row = new OctoratePreparation
            {
                OrgId = owner,
                PropertyId = property.Id,
                Environment = environment,
                AccommodationId = id,
                Status = OctoratePreparationStatus.WaitingForLicense,
                EncryptedRefreshToken = "example-test-only",
            };
            db.OctoratePreparations.Add(row);
            return row;
        }

        Task<OctorateRequestGrant> Permit(string path, HttpMethod? method = null) =>
            boundary.AuthorizeAsync(org, method ?? HttpMethod.Get, new Uri("https://octorate.example/connect/rest/" + path), default);

        var first = Add(org, "101");
        var second = Add(org, "202");
        Add(Guid.NewGuid(), "303");
        Add(org, "404", OctorateEnvironment.Production);
        await db.SaveChangesAsync();

        using (scope.UsePreparation(org, "101"))
        {
            Assert.Equal(new OctorateRequestGrant(org, first.Id), await Permit("v1/accommodation/101?fields=license"));
            Assert.Equal(new OctorateRequestGrant(org, first.Id), await Permit("v3/roomrates/101", HttpMethod.Post));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/reservation/101"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v3/roomrates/202"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/api/configuration"));
        }
        foreach (var outside in new[] { "303", "404" })
        {
            using (scope.UsePreparation(org, outside))
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit($"v1/accommodation/{outside}"));
        }
        using (scope.UsePreparation(Guid.NewGuid(), "101"))
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/accommodation/101"));
        using (scope.Use(org))
            Assert.Null((await Permit("v1/accommodation/101")).PreparationId);

        var connection = new OctorateConnection
        {
            OrgId = org,
            Environment = OctorateEnvironment.Test,
            UsesMasterAccount = true,
            Status = OctorateConnectionStatus.Connected,
        };
        db.OctorateConnections.Add(connection);
        foreach (var row in new[] { first, second })
        {
            row.Status = OctoratePreparationStatus.Ready;
            db.OctorateListingMappings.Add(new OctorateListingMapping
            {
                OrgId = org,
                ConnectionId = connection.Id,
                PropertyId = row.PropertyId,
                OctorateAccommodationId = row.AccommodationId!,
                Status = OctorateMappingStatus.Confirmed,
            });
        }
        await db.SaveChangesAsync();
        using (scope.Use(org))
        {
            Assert.Equal(new OctorateRequestGrant(org, first.Id), await Permit("v1/calendar/101"));
            Assert.Equal(new OctorateRequestGrant(org, second.Id), await Permit("v1/connection?accommodation=202"));
            Assert.Equal(new OctorateRequestGrant(master), await Permit("v1/api/configuration"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/calendar/303"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/connection?accommodation=101&accommodation=202"));
            Assert.Equal(new OctorateRequestGrant(org, first.Id), await Permit("v1/pms/101"));
            Assert.Equal(new OctorateRequestGrant(org, second.Id), await Permit("v1/accommodation/recentMessages?property=202"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/accommodation/recentMessages?property=303"));
            Assert.Equal(new OctorateRequestGrant(master), await Permit("v2/checkin/city/IT"));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v2/checkin/city/IT", HttpMethod.Post));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/calendar/bulk", HttpMethod.Post));
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/subscription"));
            using (scope.UseAccommodation("101"))
            {
                Assert.Equal(new OctorateRequestGrant(org, first.Id), await Permit("v1/calendar/bulk", HttpMethod.Post));
                Assert.Equal(new OctorateRequestGrant(org, second.Id), await Permit("v1/calendar/202"));
                Assert.Equal(new OctorateRequestGrant(org, first.Id), await Permit("v1/subscription"));
                Assert.Equal(new OctorateRequestGrant(org, first.Id), await Permit("v1/subscription/RESERVATION_CREATED", HttpMethod.Post));
            }
            using (scope.UseAccommodation("303"))
            {
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/calendar/bulk", HttpMethod.Post));
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/subscription"));
            }
            second.EncryptedRefreshToken = null;
            await db.SaveChangesAsync();
            Assert.Equal(new OctorateRequestGrant(master), await Permit("v1/calendar/202"));
            using (scope.UseAccommodation("202"))
            {
                await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/calendar/bulk", HttpMethod.Post));
                Assert.Equal(new OctorateRequestGrant(master), await Permit("v1/subscription"));
            }
            second.EncryptedRefreshToken = "example-test-only";
            await db.SaveChangesAsync();

            var firstProperty = await db.Properties.SingleAsync(p => p.Id == first.PropertyId);
            firstProperty.IsActive = false;
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/calendar/101"));
            connection.HasManagedConsent = true;
            await db.SaveChangesAsync();
            Assert.Equal(new OctorateRequestGrant(org), await Permit("v1/calendar/202"));

            connection.Status = OctorateConnectionStatus.Disconnected;
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v1/calendar/202"));
            connection.UsesMasterAccount = false;
            connection.HasManagedConsent = false;
            connection.Status = OctorateConnectionStatus.Connected;
            await db.SaveChangesAsync();
            Assert.Equal(new OctorateRequestGrant(org), await Permit("v1/calendar/202"));
        }
        using (scope.UsePreparation(org, "202"))
            await Assert.ThrowsAsync<OctorateAuthException>(() => Permit("v3/roomrates/202"));
    }
}
