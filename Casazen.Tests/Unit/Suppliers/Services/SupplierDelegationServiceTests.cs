using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Suppliers.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Suppliers.Services;

public class SupplierDelegationServiceTests
{
    private static readonly Guid AgencyOrgId = Guid.NewGuid();
    private static readonly Guid SupplierOrgId = Guid.NewGuid();
    private const string AdminUserId = "auth0|agency-admin";

    [Fact]
    public async Task FindGrantAsync_RelationWithDelegatedAccess_GrantsTheAgencyOnTheSupplier()
    {
        await using var db = CreateDb();
        AddRelation(db, AgencyOrgId, SupplierOrgId, delegated: true);
        await db.SaveChangesAsync();

        var grant = await Service(db, on: true).FindGrantAsync(AgencyOrgId, SupplierOrgId, AdminUserId);

        Assert.Equal(new SupplierDelegationGrant(AgencyOrgId, SupplierOrgId, AdminUserId), grant);
    }

    [Fact]
    public async Task FindGrantAsync_FlagOff_GrantsNothing()
    {
        await using var db = CreateDb();
        AddRelation(db, AgencyOrgId, SupplierOrgId, delegated: true);
        await db.SaveChangesAsync();

        Assert.Null(await Service(db, on: false).FindGrantAsync(AgencyOrgId, SupplierOrgId, AdminUserId));
    }

    [Fact]
    public async Task FindGrantAsync_RelationWithoutDelegatedAccess_GrantsNothing()
    {
        await using var db = CreateDb();
        AddRelation(db, AgencyOrgId, SupplierOrgId, delegated: false);
        await db.SaveChangesAsync();

        Assert.Null(await Service(db, on: true).FindGrantAsync(AgencyOrgId, SupplierOrgId, AdminUserId));
    }

    [Fact]
    public async Task FindGrantAsync_DelegationOfAnotherAgency_GrantsNothing()
    {
        await using var db = CreateDb();
        AddRelation(db, Guid.NewGuid(), SupplierOrgId, delegated: true);
        await db.SaveChangesAsync();

        Assert.Null(await Service(db, on: true).FindGrantAsync(AgencyOrgId, SupplierOrgId, AdminUserId));
    }

    [Fact]
    public async Task FindGrantAsync_RemovedRelation_GrantsNothing()
    {
        await using var db = CreateDb();
        AddRelation(db, AgencyOrgId, SupplierOrgId, delegated: true).RemovedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        Assert.Null(await Service(db, on: true).FindGrantAsync(AgencyOrgId, SupplierOrgId, AdminUserId));
    }

    [Fact]
    public async Task AgencyRequestIdsAsync_KeepsOnlyTheAgencyRequestsToThatSupplier()
    {
        await using var db = CreateDb();
        var agencyRequest = AddRequest(db, AgencyOrgId, SupplierOrgId);
        var otherCustomer = AddRequest(db, Guid.NewGuid(), SupplierOrgId);
        var otherSupplier = AddRequest(db, AgencyOrgId, Guid.NewGuid());
        await db.SaveChangesAsync();
        var grant = new SupplierDelegationGrant(AgencyOrgId, SupplierOrgId, AdminUserId);

        var ids = await Service(db, on: true).AgencyRequestIdsAsync(grant, [agencyRequest, otherCustomer, otherSupplier]);

        Assert.Equal(new[] { agencyRequest }, ids);
    }

    private static SupplierDelegationService Service(AppDbContext db, bool on) =>
        new(db, on ? new TestFeatureFlags(FeatureFlags.SupplierDelegatedAccess) : new TestFeatureFlags());

    private static TrustedSupplier AddRelation(AppDbContext db, Guid agencyOrgId, Guid supplierOrgId, bool delegated)
    {
        var relation = new TrustedSupplier
        {
            OrgId = agencyOrgId,
            SupplierOrgId = supplierOrgId,
            DelegatedAccessEnabled = delegated,
            CreatedAt = DateTime.UtcNow,
        };
        db.TrustedSuppliers.Add(relation);
        return relation;
    }

    private static Guid AddRequest(AppDbContext db, Guid hostOrgId, Guid supplierOrgId)
    {
        var request = new ServiceRequest
        {
            OrgId = hostOrgId,
            PropertyId = Guid.NewGuid(),
            SupplierOrgId = supplierOrgId,
            Category = "cleaning",
        };
        db.ServiceRequests.Add(request);
        return request.Id;
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}
