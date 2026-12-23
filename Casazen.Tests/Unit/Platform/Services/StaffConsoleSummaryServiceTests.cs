using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Platform.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Platform.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Services;

public class StaffConsoleSummaryServiceTests
{
    private sealed class CallerTenant(Guid orgId) : ITenantContext
    {
        public Guid? OrgId => orgId;
        public bool FilterEnabled => true;
    }

    private static AppDbContext Database(string name, Guid callerOrgId) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, new CallerTenant(callerOrgId));

    private static OrgEntity Org(string slug, DateTime createdAt, SubscriptionStatus status = SubscriptionStatus.Active) => new()
    {
        Id = Guid.NewGuid(),
        Name = $"TEST {slug}",
        Slug = slug,
        DisplayName = $"TEST {slug}",
        ContactEmail = $"{slug}@example.com",
        CreatedAt = createdAt,
        SubscriptionStatus = status,
    };

    private static Property Home(Guid orgId, PropertyComplianceStatus status) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = orgId,
        OwnerId = "owner",
        Name = "TEST Casa",
        Address = "Via Test 1",
        City = "Roma",
        ComplianceStatus = status,
    };

    [Theory]
    [InlineData(0, false, false, WorkspaceActivationStates.NoProperty)]
    [InlineData(0, true, true, WorkspaceActivationStates.NoProperty)]
    [InlineData(2, false, true, WorkspaceActivationStates.ChannelsToConnect)]
    [InlineData(2, true, false, WorkspaceActivationStates.ToComplete)]
    [InlineData(2, true, true, WorkspaceActivationStates.Active)]
    public void ActivationState_ReportsTheFirstMissingStep(int properties, bool channel, bool allActive, string expected) =>
        Assert.Equal(expected, WorkspaceActivationStates.Of(properties, channel, allActive));

    [Theory]
    [InlineData(null, WorkspaceActivationStates.SupplierToActivate)]
    [InlineData(SupplierStatus.Pending, WorkspaceActivationStates.SupplierToActivate)]
    [InlineData(SupplierStatus.Active, WorkspaceActivationStates.Active)]
    [InlineData(SupplierStatus.Suspended, WorkspaceActivationStates.SupplierSuspended)]
    public async Task NewWorkspaces_ASupplierIsJudgedOnItsProfile_NeverOnProperties(SupplierStatus? status, string expected)
    {
        var supplier = Org("lavanderia", new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc));
        supplier.OrgType = OrgType.Supplier;
        await using var db = Database($"staff-console-{Guid.NewGuid()}", Guid.NewGuid());
        db.Orgs.Add(supplier);
        if (status is { } value)
            db.SupplierProfiles.Add(new SupplierProfile { OrgId = supplier.Id, Status = value, LegalName = "TEST lavanderia", Email = "lavanderia@example.com" });
        await db.SaveChangesAsync();

        var workspace = Assert.Single(await new StaffConsoleSummaryService(db).GetNewWorkspacesAsync(5, default));

        Assert.Equal((OrgType.Supplier, expected), (workspace.OrgType, workspace.ActivationState));
    }

    [Fact]
    public async Task Summary_CountsEveryWorkspace_NotOnlyTheCallersOne()
    {
        var day = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var empty = Org("vuoto", day);
        var unlinked = Org("senza-canali", day.AddDays(1), SubscriptionStatus.PastDue);
        var pending = Org("da-completare", day.AddDays(2), SubscriptionStatus.Unpaid);
        var live = Org("attivo", day.AddDays(3), SubscriptionStatus.Incomplete);
        await using var db = Database($"staff-console-{Guid.NewGuid()}", empty.Id);
        db.Orgs.AddRange(empty, unlinked, pending, live);
        db.Properties.Add(Home(unlinked.Id, PropertyComplianceStatus.Active));
        var pendingHome = Home(pending.Id, PropertyComplianceStatus.Pending);
        var liveHome = Home(live.Id, PropertyComplianceStatus.Active);
        db.Properties.AddRange(pendingHome, liveHome, new Property
        {
            Id = Guid.NewGuid(),
            OrgId = live.Id,
            OwnerId = "owner",
            Name = "TEST Rimossa",
            Address = "Via Test 2",
            City = "Roma",
            ComplianceStatus = PropertyComplianceStatus.Pending,
            IsDeleted = true,
        });
        db.OtaIntegrations.Add(new OtaIntegration { OrgId = pending.Id, PropertyId = pendingHome.Id, Platform = "Airbnb", ExternalPropertyId = "p" });
        db.PropertyICalFeeds.Add(new PropertyICalFeed { OrgId = live.Id, PropertyId = liveHome.Id, ImportUrl = "https://example.com/test.ics" });
        db.PlatformInvoices.AddRange(
            new PlatformInvoice { OrgId = live.Id, SdiStatus = PlatformInvoiceSdiStatuses.Rejected, SdiTransmissionId = "t1", SdiStatusUpdatedAt = day },
            new PlatformInvoice { OrgId = pending.Id, SdiStatus = PlatformInvoiceSdiStatuses.Delivered, SdiTransmissionId = "t2", SdiStatusUpdatedAt = day.AddDays(4) },
            new PlatformInvoice { OrgId = unlinked.Id, SdiStatus = PlatformInvoiceSdiStatuses.Pending, TaxReviewReason = "vat_unverified" });
        await db.SaveChangesAsync();
        Assert.Equal(0, await db.Properties.CountAsync());
        var service = new StaffConsoleSummaryService(db);

        var counts = await service.GetNavCountsAsync(includeAssistRequests: false, default);
        var workspaces = await service.GetNewWorkspacesAsync(3, default);
        var invoicing = await service.GetPlatformInvoicingAsync(default);

        Assert.Equal(new StaffNavCounts(2, 0, null, 3), counts);
        Assert.Equal(
            [("attivo", 1, WorkspaceActivationStates.Active), ("da-completare", 1, WorkspaceActivationStates.ToComplete),
                ("senza-canali", 1, WorkspaceActivationStates.ChannelsToConnect)],
            workspaces.Select(w => (w.Name["TEST ".Length..], w.Properties, w.ActivationState)).ToArray());
        Assert.Equal("attivo@example.com", workspaces[0].ContactEmail);
        Assert.Equal(new StaffPlatformInvoicing(2, 1, day.AddDays(4)), invoicing);
    }
}
