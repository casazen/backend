using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Casazen.Infrastructure.Services;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using Organization = Casazen.Core.Entities.Org;

namespace Casazen.Tests.Unit.Octorate;

public sealed class PropertyImportActivationTests
{
    [Fact]
    public async Task Import_ReusesTodoAndPreservesHostEditsAndObservedPrices()
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.Description = string.Empty;
        property.NightlyRate = 0;
        await db.SaveChangesAsync();
        var service = new PropertyImportReviewService(db, TimeProvider.System);
        var source = "https://quokka.kross.travel/lario-suite-brienno";
        var description = new string('d', 10_000);
        var snapshot = new PropertyImportSnapshot("Kross", "lario-suite-brienno", source, null, description, description,
            70.83m, "EUR",
            [
                new("nr", "Non rimborsabile", "EUR", "night", 2, 70.83m, new(2026, 12, 10), new(2026, 12, 12), "Non rimborsabile", null, null, null, null),
                new("std", "Standard", "EUR", "night", 2, 75.35m, new(2026, 12, 10), new(2026, 12, 12), null, null, null, null, null),
                new("flex", "Super Flex", "EUR", "night", 2, 82.89m, new(2026, 12, 10), new(2026, 12, 12), null, null, null, null, null),
            ],
            [new("beds", "confirm", "La descrizione e i dati strutturati differiscono.", source)],
            new Dictionary<string, string> { ["unmapped"] = "source value" });
        var scope = new HostScope(property.OrgId);

        var review = await service.RecordAsync(property.OrgId, property.Id, snapshot, CancellationToken.None);
        Assert.Equal(3, review.Snapshot.RatePlans.Count);
        Assert.Equal(description, property.Description);
        Assert.Equal(description, SitePropertyProfileJson.Parse(property.SiteProfileJson).Translations["en"].Description);
        Assert.Equal(70.83m, property.NightlyRate);
        Assert.Single(review.OpenFindings);

        property.NightlyRate = 110;
        property.Description = "Valore modificato dall'host";
        await db.SaveChangesAsync();
        await service.RecordAsync(property.OrgId, property.Id, snapshot with { NightlyRate = 80, DescriptionIt = "Nuovo valore sorgente" }, CancellationToken.None);

        Assert.Single(await db.InternalActivities.ToListAsync());
        Assert.Equal(110m, property.NightlyRate);
        Assert.Equal("Valore modificato dall'host", property.Description);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(new HostScope(Guid.NewGuid()), property.Id, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(new HostScope(property.OrgId, "a-different-owner"), property.Id, CancellationToken.None));

        var confirmed = await service.RecheckAsync(scope, property.Id, "beds", CancellationToken.None);
        Assert.Empty(confirmed.OpenFindings);
        Assert.Equal(InternalActivity.StatusCompleted, (await db.InternalActivities.SingleAsync()).Status);
    }

    [Fact]
    public async Task SharedBoundary_OnlyAuthorizesTheAssignedPropertyOfEachOrganization()
    {
        await using var db = Database();
        var master = Guid.NewGuid();
        var first = AddProperty(db, Guid.NewGuid());
        var second = AddProperty(db, Guid.NewGuid());
        foreach (var (property, id) in new[] { (first, "101"), (second, "202") })
        {
            var connection = new OctorateConnection
            {
                OrgId = property.OrgId,
                UsesMasterAccount = true,
                Environment = OctorateEnvironment.Test,
                Status = OctorateConnectionStatus.Connected,
            };
            db.OctorateConnections.Add(connection);
            db.OctorateListingMappings.Add(new OctorateListingMapping
            {
                OrgId = property.OrgId,
                ConnectionId = connection.Id,
                PropertyId = property.Id,
                OctorateAccommodationId = id,
                Status = OctorateMappingStatus.Confirmed,
            });
        }
        await db.SaveChangesAsync();
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var boundary = new OctorateMasterBoundary(db, Options.Create(new OctorateOptions { MasterOrganizationId = master }), host.Object);

        Assert.Equal(["101"], await boundary.AssignedAsync(first.OrgId, CancellationToken.None) ?? []);
        Assert.Equal(["202"], await boundary.AssignedAsync(second.OrgId, CancellationToken.None) ?? []);
        Assert.Equal(new OctorateRequestGrant(master), await boundary.AuthorizeAsync(first.OrgId, HttpMethod.Get,
            new Uri("https://api.example.test/connect/rest/v1/connection?accommodation=101"), CancellationToken.None));
        await Assert.ThrowsAsync<OctorateAuthException>(() => boundary.AuthorizeAsync(first.OrgId, HttpMethod.Post,
            new Uri("https://api.example.test/connect/rest/v1/connection/IMPORT_ROOMS/202/9"), CancellationToken.None));
        await Assert.ThrowsAsync<OctorateAuthException>(() => boundary.AuthorizeAsync(first.OrgId, HttpMethod.Get,
            new Uri("https://api.example.test/connect/rest/v1/accommodation?page=0"), CancellationToken.None));
    }

    [Fact]
    public async Task PreparationCandidates_ShowExistingListingsWithoutImportAndExcludeMasterMappedAndQueuedListings()
    {
        await using var db = Database();
        var org = new Organization { Name = "Quokka360", Slug = "quokka360", ContactEmail = "booking@example.com" };
        var master = new Organization { Name = "Master", Slug = "master" };
        db.Orgs.AddRange(org, master);
        AddProperty(db, master.Id).Name = "Master property";
        var candidate = AddProperty(db, org.Id);
        AddProperty(db, org.Id).PublishedOnSite = false;
        var linked = AddProperty(db, org.Id);
        var queued = AddProperty(db, org.Id);
        var connection = new OctorateConnection { OrgId = org.Id, Environment = OctorateEnvironment.Test };
        db.OctorateConnections.Add(connection);
        db.OctorateListingMappings.Add(new OctorateListingMapping
        {
            OrgId = org.Id,
            ConnectionId = connection.Id,
            PropertyId = linked.Id,
            Status = OctorateMappingStatus.Confirmed,
            OctorateAccommodationId = "101",
        });
        db.OctoratePreparations.Add(new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = org.Id,
            PropertyId = queued.Id,
            Environment = OctorateEnvironment.Test,
        });
        await db.SaveChangesAsync();
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var service = new OctoratePreparationService(db, Mock.Of<IOctorateApiClient>(), Mock.Of<IOctorateOrgScope>(), null!,
            Options.Create(new OctorateOptions { MasterOrganizationId = master.Id }), host.Object, TimeProvider.System);

        var result = Assert.Single((await service.CandidatesAsync(null, CancellationToken.None)).Items);
        Assert.Equal((candidate.Id, "Lario Suite", "Quokka360"), (result.PropertyId, result.PropertyName, result.OrganizationName));
        Assert.Equal(["location", "contact.phone"], result.MissingFields);
        Assert.Single((await service.CandidatesAsync("QUOKKA", CancellationToken.None)).Items);
        Assert.Equal(candidate.Id, Assert.Single((await service.CandidatesAsync(candidate.Id.ToString(), CancellationToken.None)).Items).PropertyId);
        Assert.Empty((await service.CandidatesAsync("unmatched", CancellationToken.None)).Items);
    }

    [Fact]
    public async Task ConnectionOverviewSharesTheCurrentDetailAndContainsOnlyVisibleShortRentProperties()
    {
        await using var db = Database();
        var organization = Guid.NewGuid();
        var waiting = AddProperty(db, organization);
        var unprepared = AddProperty(db, organization);
        var hidden = AddProperty(db, organization);
        hidden.OwnerId = "another-owner";
        AddProperty(db, organization).RentalMode = RentalMode.Long;
        AddProperty(db, Guid.NewGuid());
        var lastCheck = new DateTime(2026, 12, 3, 7, 30, 0, DateTimeKind.Utc);
        db.OctoratePreparations.Add(new OctoratePreparation
        {
            OrgId = organization,
            PropertyId = waiting.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.WaitingForLicense,
            ErrorCode = "octorate_auth_failed",
            LastCheckedAt = lastCheck,
        });
        await db.SaveChangesAsync();
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var boundary = new OctorateMasterBoundary(db, Options.Create(new OctorateOptions()), host.Object);
        var service = new PropertyActivationServices(db, Mock.Of<IOnboardingAssistService>(), host.Object, boundary);
        var scope = new HostScope(organization, OwnerId: waiting.OwnerId);
        var rows = await service.ConnectionsAsync(scope, CancellationToken.None);

        Assert.Equal(2, rows.Count);
        var pending = Assert.Single(rows, row => row.PropertyId == waiting.Id);
        Assert.Equal("Unlinked", pending.AssociationStatus);
        Assert.Equal("AccessRefused", pending.PreparationReason);
        Assert.Equal(lastCheck, pending.LastCheckedAt);
        Assert.Null(Assert.Single(rows, row => row.PropertyId == unprepared.Id).PreparationStatus);
        Assert.Equal(pending.PreparationReason, (await service.GetAsync(scope, waiting.Id, CancellationToken.None)).PreparationReason);
    }

    [Fact]
    public async Task PreparedHouse_IsReadyOnceStructureRoomCalendarAndBookingsAreInSync_WhateverTheMessagesSay()
    {
        await using var db = Database();
        var orgId = Guid.NewGuid();
        var property = AddProperty(db, orgId);
        var unlinked = AddProperty(db, orgId);
        var connection = new OctorateConnection
        {
            OrgId = orgId,
            Environment = OctorateEnvironment.Test,
            UsesMasterAccount = true,
            Status = OctorateConnectionStatus.Connected,
        };
        var preparation = new OctoratePreparation
        {
            OrgId = orgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.Ready,
            AccommodationId = "20318",
        };
        var mapping = new OctorateListingMapping
        {
            OrgId = orgId,
            ConnectionId = connection.Id,
            PropertyId = property.Id,
            OctorateAccommodationId = "20318",
            OctorateProductId = "970168",
            Status = OctorateMappingStatus.Confirmed,
        };
        db.AddRange(connection, preparation, mapping, new OtaMessageSyncState
        {
            OrgId = orgId,
            PropertyId = property.Id,
            ConnectionId = connection.Id,
            OctorateAccommodationId = "20318",
            LastError = OtaMessageSyncErrorCodes.ChatNotLicensed,
        });
        await db.SaveChangesAsync();
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var service = new PropertyActivationServices(db, Mock.Of<IOnboardingAssistService>(), host.Object,
            new OctorateMasterBoundary(db, Options.Create(new OctorateOptions()), host.Object));
        var scope = new HostScope(orgId);
        var ct = CancellationToken.None;

        var syncing = (await service.GetAsync(scope, property.Id, ct)).Sync!;
        Assert.False(syncing.Ready);
        Assert.Equal([("structure", "done"), ("room", "done"), ("calendar", "pending"), ("bookings", "pending")],
            syncing.Steps.Select(step => (step.Key, step.State)));
        Assert.Equal("chatNotLicensed", syncing.Messages);
        Assert.Null((await service.GetAsync(scope, unlinked.Id, ct)).Sync);

        db.CalendarChangeProcesses.Add(new CalendarChangeProcess
        {
            Id = OctorateLinkActivation.PublicationIdOf(preparation.Id),
            OrgId = orgId,
            State = CalendarChangeState.Sent,
        });
        mapping.BookingsImportedThrough = new DateTime(2026, 12, 4, 16, 30, 0, DateTimeKind.Utc);
        await db.SaveChangesAsync();

        var synced = (await service.GetAsync(scope, property.Id, ct)).Sync!;
        Assert.True(synced.Ready);
        Assert.Equal("chatNotLicensed", synced.Messages);
        var rows = await service.ConnectionsAsync(scope, ct);
        Assert.True(Assert.Single(rows, row => row.PropertyId == property.Id).Synced);
        Assert.False(Assert.Single(rows, row => row.PropertyId == unlinked.Id).Synced);
    }

    [Fact]
    public async Task PortalSelectionRequiresThePropertyAndRoomOnItsCurrentConnection()
    {
        await using var db = Database();
        var orgId = Guid.NewGuid();
        var property = AddProperty(db, orgId);
        var tenant = new HostScope(orgId);
        var connection = new OctorateConnection { OrgId = orgId, Environment = OctorateEnvironment.Test, Status = OctorateConnectionStatus.Connected };
        var mapping = new OctorateListingMapping
        {
            OrgId = orgId,
            ConnectionId = connection.Id,
            PropertyId = property.Id,
            OctorateAccommodationId = "test-accommodation",
            Status = OctorateMappingStatus.Confirmed,
        };
        db.AddRange(connection, mapping);
        await db.SaveChangesAsync();
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var boundary = new OctorateMasterBoundary(db, Options.Create(new OctorateOptions()), host.Object);
        var service = new PropertyActivationServices(db, Mock.Of<IOnboardingAssistService>(), host.Object, boundary);
        var ct = CancellationToken.None;

        Assert.Equal("NeedsRoom", (await service.GetAsync(tenant, property.Id, ct)).AssociationStatus);
        var missing = await Assert.ThrowsAsync<DomainConflictException>(() => service.SetPortalsAsync(tenant, property.Id, ["142"], ct));
        Assert.Equal(MarketplaceActivationErrorCodes.PropertyNotLinked, missing.Code);
        mapping.OctorateProductId = "test-room";
        await db.SaveChangesAsync();
        Assert.Equal("Linked", (await service.GetAsync(tenant, property.Id, ct)).AssociationStatus);
        connection.Environment = OctorateEnvironment.Production;
        await db.SaveChangesAsync();
        Assert.Equal("Unlinked", (await service.GetAsync(tenant, property.Id, ct)).AssociationStatus);
        Assert.Null(property.RequiredActivationPortalsJson);
    }

    [Fact]
    public async Task PreparationRun_RecordsEnvironmentMismatchAndCanResumeAgainstExplicitlyEnabledProduction()
    {
        await using var db = Database();
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            Environment = OctorateEnvironment.Test,
        };
        db.OctoratePreparations.Add(row);
        await db.SaveChangesAsync();

        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        api.Setup(client => client.GetConfigurationAsync(CancellationToken.None))
            .ReturnsAsync(new OctorateConfiguration("PRODUCTION", null, null, null));
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(environment => environment.EnvironmentName).Returns("Staging");
        var options = new OctorateOptions { MasterOrganizationId = Guid.NewGuid(), BillingNetworkName = "test-network" };
        var service = new OctoratePreparationService(db, api.Object, Mock.Of<IOctorateOrgScope>(), null!,
            Options.Create(options), host.Object, TimeProvider.System);

        await Assert.ThrowsAsync<OctorateWrongEnvironmentException>(() =>
            service.RunAsync(row.BatchId, "staff", CancellationToken.None));

        db.ChangeTracker.Clear();
        var failed = Assert.Single((await service.ViewAsync(row.BatchId, CancellationToken.None)).Rows);
        Assert.Equal("NeedsReview", failed.Status);
        Assert.Equal("octorate_preparation_environment_mismatch", failed.ErrorCode);
        Assert.Null(failed.AccommodationId);
        Assert.Equal(OctoratePreparationOperation.ReadConfiguration, failed.LastFailedOperation);
        Assert.Null(failed.LastUpstreamStatusCode);
        Assert.NotNull(failed.LastCheckedAt);

        options.AllowProductionApiInTest = true;
        await service.RunAsync(row.BatchId, "staff", CancellationToken.None);

        db.ChangeTracker.Clear();
        var resumed = Assert.Single((await service.ViewAsync(row.BatchId, CancellationToken.None)).Rows);
        Assert.Equal("octorate_preparation_invalid_data", resumed.ErrorCode);
        api.Verify(client => client.GetConfigurationAsync(CancellationToken.None), Times.Exactly(2));
    }

    [Fact]
    public async Task StaffPreparation_ShowsOnlyReachablePropertiesAndProtectsThePendingAssignment()
    {
        await using var db = Database();
        var orgId = Guid.NewGuid();
        var visible = AddProperty(db, orgId);
        var restricted = AddProperty(db, orgId);
        restricted.OwnerId = "other-owner";
        var differentEnvironment = AddProperty(db, orgId);
        var otherOrg = AddProperty(db, Guid.NewGuid());
        foreach (var property in new[] { visible, restricted, differentEnvironment, otherOrg })
        {
            property.IsActive = true;
            db.OctoratePreparations.Add(new OctoratePreparation
            {
                BatchId = Guid.NewGuid(),
                OrgId = property.OrgId,
                PropertyId = property.Id,
                Status = OctoratePreparationStatus.WaitingForLicense,
                Environment = property == differentEnvironment ? OctorateEnvironment.Production : OctorateEnvironment.Test,
                SupplierReference = property == visible ? "supplier-ticket" : null,
                ErrorCode = property == visible ? OctorateAuthException.RefusedCode : null,
            });
        }
        await db.SaveChangesAsync();

        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var options = Options.Create(new OctorateOptions { MasterOrganizationId = Guid.NewGuid() });
        var service = new OctoratePreparationService(db, Mock.Of<IOctorateApiClient>(), Mock.Of<IOctorateOrgScope>(), null!,
            options, host.Object, TimeProvider.System);
        var boundary = new OctorateMasterBoundary(db, options, host.Object);

        var row = Assert.Single(await service.ForHostAsync(new HostScope(orgId, visible.OwnerId), CancellationToken.None));
        Assert.Equal(visible.Id, row.PropertyId);
        Assert.Equal(OctoratePreparationStatus.WaitingForLicense, row.Status);
        Assert.Equal("AccessRefused", row.Reason);
        Assert.Null(row.LastCheckedAt);
        Assert.True(await boundary.IsAwaitingAssignmentAsync(orgId, CancellationToken.None));

        db.OctorateConnections.Add(new OctorateConnection { OrgId = orgId, Environment = OctorateEnvironment.Test });
        await db.SaveChangesAsync();
        Assert.False(await boundary.IsAwaitingAssignmentAsync(orgId, CancellationToken.None));
    }

    [Fact]
    public async Task PreparationVerification_AssignsExistingAccommodationWithoutSupplierReference()
    {
        await using var db = Database();
        var orgId = Guid.NewGuid();
        var property = AddProperty(db, orgId);
        property.IsActive = true;
        property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = orgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.WaitingForLicense,
            AccommodationId = "101",
            UpdatedAt = DateTime.UtcNow.AddDays(-1),
        };
        var queued = new OctoratePreparation
        {
            BatchId = row.BatchId,
            OrgId = orgId,
            PropertyId = AddProperty(db, orgId).Id,
            Environment = OctorateEnvironment.Test,
        };
        db.OctoratePreparations.AddRange(row, queued);
        await db.SaveChangesAsync();

        var ct = CancellationToken.None;
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        api.Setup(client => client.GetConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        api.Setup(client => client.GetPropertyAsync("101", ct)).ReturnsAsync(new OctorateProperty { Id = "101", NetworkAccessEnabled = true });
        api.SetupSequence(client => client.GetAccommodationLicenseAsync("101", ct))
            .ReturnsAsync(new OctorateLicense("FREE", new Dictionary<string, bool>(), 0, null))
            .ReturnsAsync(new OctorateLicense("PRO", new Dictionary<string, bool>(), 1, null));
        api.Setup(client => client.GetRoomsAsync("101", ct)).ReturnsAsync([new OctorateRoom { Id = "201" }]);
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var options = new OctorateOptions { MasterOrganizationId = Guid.NewGuid(), BillingNetworkName = "test-network" };
        var service = new OctoratePreparationService(db, api.Object, Mock.Of<IOctorateOrgScope>(), null!,
            Options.Create(options), host.Object, TimeProvider.System);

        await service.VerifyPendingAsync(ct);
        Assert.Equal("octorate_preparation_license_inactive", row.ErrorCode);
        Assert.NotNull(row.LastCheckedAt);
        Assert.Null(row.LastFailedOperation);
        Assert.Null(row.LastUpstreamStatusCode);
        Assert.Empty(await db.OctorateConnections.ToListAsync(ct));
        await service.VerifyPendingAsync(ct);
        api.Verify(client => client.GetAccommodationLicenseAsync("101", ct), Times.Once);

        row.UpdatedAt = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync(ct);
        await service.VerifyPendingAsync(ct);
        await service.VerifyPendingAsync(ct);

        Assert.Equal(OctoratePreparationStatus.Ready, row.Status);
        Assert.Null(row.SupplierReference);
        Assert.Equal(OctoratePreparationStatus.Queued, queued.Status);
        var connection = Assert.Single(await db.OctorateConnections.ToListAsync(ct));
        Assert.Equal(orgId, connection.OrgId);
        Assert.True(connection.UsesMasterAccount);
        var mapping = Assert.Single(await db.OctorateListingMappings.ToListAsync(ct));
        Assert.Equal((property.Id, "101", "201"), (mapping.PropertyId, mapping.OctorateAccommodationId, mapping.OctorateProductId));
        Assert.Equal(OctorateMappingStatus.Confirmed, mapping.Status);
    }

    [Fact]
    public async Task PropertyDetail_SharesReadOnlyLicenseAndInventoryFactsOnlyWithTheOwner()
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        var verifiedAt = new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc);
        db.Add(new OctoratePreparation
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.WaitingForLicense,
            ErrorCode = "octorate_preparation_license_inactive",
            AccommodationVerifiedAt = verifiedAt,
            VerifiedLicenseTier = "FREE",
            VerifiedRoomsLimit = 3,
            VerifiedLicenseExpiry = new DateOnly(2028, 1, 1),
            InventoryRoomCount = 1,
            LicenseApiPermission = "READONLY",
        });
        await db.SaveChangesAsync();
        var host = Mock.Of<IHostEnvironment>(h => h.EnvironmentName == "Staging");
        var boundary = new OctorateMasterBoundary(db, Options.Create(new OctorateOptions()), host);
        var activation = new PropertyActivationServices(db, null!, host, boundary);
        var ct = CancellationToken.None;
        var detail = await activation.GetAsync(new HostScope(property.OrgId, property.OwnerId), property.Id, ct);
        Assert.Equal(verifiedAt, detail.AccommodationVerifiedAt);
        Assert.Equal(("FREE", 3, new DateOnly(2028, 1, 1), 1, "FreeTier"),
            (detail.VerifiedLicenseTier, detail.VerifiedRoomsLimit, detail.VerifiedLicenseExpiry, detail.InventoryRoomCount, detail.LicenseBlockReason));
        Assert.Equal("Unlinked", detail.AssociationStatus);
        await Assert.ThrowsAsync<NotFoundException>(() => activation.GetAsync(new HostScope(Guid.NewGuid()), property.Id, ct));
    }

    [Theory]
    [InlineData("FREE", 2, 1, 0, "FREE", "FreeTier")]
    [InlineData("PRO", 2, -1, null, "PRO", "Expired")]
    [InlineData(null, 2, 1, 2, null, "UnconfirmedTier")]
    [InlineData(" free ", 0, 1, null, "FREE", "FreeTier")]
    public async Task ProvisionedPropertyWithBlockedLicense_InspectsInventoryAndNeverCreatesOrMapsRooms(
        string? tier, int roomsLimit, int expiryOffset, int? inventory, string? normalizedTier, string block)
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.IsActive = property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = inventory.HasValue ? OctoratePreparationStatus.WaitingForLicense : OctoratePreparationStatus.NeedsReview,
            AccommodationId = "201",
            EncryptedRefreshToken = "creation-test",
            InventoryRoomCount = 8,
        };
        db.Add(row);
        await db.SaveChangesAsync();
        var ct = CancellationToken.None;
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var service = PreparationService(db, api, new OctorateOrgScope(NullTenantContext.Instance), clock: clock);
        var expiry = new DateOnly(2026, 12, 4).AddDays(expiryOffset);
        api.Setup(c => c.GetPlatformConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null)
        { LicensePermission = "READONLY" });
        api.Setup(c => c.GetPropertyAsync("201", ct)).ReturnsAsync(new OctorateProperty { Id = "201" });
        api.Setup(c => c.GetAccommodationLicenseAsync("201", ct)).ReturnsAsync(new OctorateLicense(tier, new Dictionary<string, bool>(), roomsLimit, expiry));
        if (inventory.HasValue)
            api.Setup(c => c.GetRoomsAsync("201", ct)).ReturnsAsync(inventory == 0 ? [] :
                [new OctorateRoom { Id = "301" }, new OctorateRoom { Id = "302", DerivedFromId = "301" },
                    new OctorateRoom { Id = "301" }, new OctorateRoom { Id = "401" }]);
        else
            api.Setup(c => c.GetRoomsAsync("201", ct)).ThrowsAsync(OctorateAuthException.Refused(403));

        await service.RunAsync(row.BatchId, "staff-test", ct);

        db.ChangeTracker.Clear();
        var staff = Assert.Single((await service.ViewAsync(row.BatchId, ct)).Rows);
        Assert.NotNull(staff.AccommodationVerifiedAt);
        Assert.Equal((normalizedTier, roomsLimit, expiry, inventory, block, "READONLY"), (staff.VerifiedLicenseTier, staff.VerifiedRoomsLimit,
            staff.VerifiedLicenseExpiry, staff.InventoryRoomCount, staff.LicenseBlockReason, staff.LicenseApiPermission));
        Assert.Equal("WaitingForLicense", staff.Status);
        Assert.Equal(block == "UnconfirmedTier" ? "octorate_preparation_license_unconfirmed" : "octorate_preparation_license_inactive", staff.ErrorCode);
        Assert.Equal(inventory.HasValue ? null : OctoratePreparationOperation.ReadRooms, staff.LastFailedOperation);
        Assert.Equal(inventory.HasValue ? null : 403, staff.LastUpstreamStatusCode);
        var owner = Assert.Single(await service.ForHostAsync(new HostScope(property.OrgId), ct));
        Assert.Equal((staff.AccommodationVerifiedAt, inventory, block), (owner.AccommodationVerifiedAt, owner.InventoryRoomCount, owner.LicenseBlockReason));
        Assert.Empty(await db.OctorateListingMappings.ToListAsync(ct));
        Assert.Null(await db.OctoratePreparations.Select(r => r.ProductCreationRequestedAt).SingleAsync(ct));
        api.Verify(c => c.GetRoomsAsync("201", ct), Times.Once);
        api.Verify(c => c.CreateRoomAsync(It.IsAny<string>(), It.IsAny<OctorateRoomCreate>(), ct), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProvisionedPropertyWithZeroRoomLimit_CreatesTheMissingRoomAndMapsIt(bool roomAlreadyCreated)
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.IsActive = property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.WaitingForLicense,
            ErrorCode = "octorate_preparation_license_inactive",
            AccommodationId = "20318",
            EncryptedRefreshToken = "creation-test",
            ProductCreationRequestedAt = roomAlreadyCreated ? DateTime.UtcNow.AddHours(-2) : null,
        };
        db.Add(row);
        await db.SaveChangesAsync();
        var ct = CancellationToken.None;
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var scope = new OctorateOrgScope(NullTenantContext.Instance);
        var jobs = new Mock<IBackgroundJobClient>();
        var service = PreparationService(db, api, scope, jobs: jobs.Object);
        api.Setup(c => c.GetPlatformConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        api.Setup(c => c.GetPropertyAsync("20318", ct)).ReturnsAsync(new OctorateProperty { Id = "20318" });
        api.Setup(c => c.GetAccommodationLicenseAsync("20318", ct))
            .ReturnsAsync(new OctorateLicense("ENTERPRISE", new Dictionary<string, bool>(), 0, null));
        var inventory = new List<OctorateRoom>();
        if (roomAlreadyCreated)
            inventory.Add(new OctorateRoom { Id = "970168", Name = "Another name" });
        api.Setup(c => c.GetRoomsAsync("20318", ct)).ReturnsAsync(() => [.. inventory]);
        api.Setup(c => c.CreateRoomAsync("20318", It.Is<OctorateRoomCreate>(room => !room.ListOnOctorateSalesPages), ct)).ReturnsAsync(() =>
        {
            Assert.Equal((property.OrgId, "20318"), (scope.OrgId, scope.PreparationAccommodationId));
            inventory.Add(new OctorateRoom { Id = "970169", Name = property.Name });
            return "970169";
        });

        await service.RunAsync(row.BatchId, "staff-test", ct);

        db.ChangeTracker.Clear();
        var staff = Assert.Single((await service.ViewAsync(row.BatchId, ct)).Rows);
        Assert.Equal(("Ready", null, null, 0, 1), (staff.Status, staff.ErrorCode, staff.LicenseBlockReason, staff.VerifiedRoomsLimit, staff.InventoryRoomCount));
        var mapping = Assert.Single(await db.OctorateListingMappings.ToListAsync(ct));
        Assert.Equal((property.Id, "20318", roomAlreadyCreated ? "970168" : "970169", OctorateMappingStatus.Confirmed),
            (mapping.PropertyId, mapping.OctorateAccommodationId, mapping.OctorateProductId, mapping.Status));
        Assert.True(Assert.Single(await db.OctorateConnections.ToListAsync(ct)).UsesMasterAccount);
        api.Verify(c => c.CreateRoomAsync(It.IsAny<string>(), It.IsAny<OctorateRoomCreate>(), ct), roomAlreadyCreated ? Times.Never() : Times.Once());
        jobs.Verify(j => j.Create(It.Is<Job>(job => job.Type == typeof(OctorateLinkActivation) && Equals(job.Args[0], row.Id)), It.IsAny<IState>()),
            Times.Once);
    }

    [Fact]
    public async Task VerifyPending_QueuesTheActivationOfEveryReadyLinkWhoseCalendarWasNeverPublished()
    {
        await using var db = Database();
        var orgId = Guid.NewGuid();
        var connection = new OctorateConnection
        {
            OrgId = orgId,
            Environment = OctorateEnvironment.Test,
            UsesMasterAccount = true,
            Status = OctorateConnectionStatus.Connected,
        };
        db.Add(connection);
        OctoratePreparation AddReady(string accommodation, string? room)
        {
            var property = AddProperty(db, orgId);
            var row = new OctoratePreparation
            {
                BatchId = Guid.NewGuid(),
                OrgId = orgId,
                PropertyId = property.Id,
                Environment = OctorateEnvironment.Test,
                Status = OctoratePreparationStatus.Ready,
                AccommodationId = accommodation,
            };
            db.Add(row);
            if (room is not null)
                db.Add(new OctorateListingMapping
                {
                    OrgId = orgId,
                    ConnectionId = connection.Id,
                    PropertyId = property.Id,
                    OctorateAccommodationId = accommodation,
                    OctorateProductId = room,
                    Status = OctorateMappingStatus.Confirmed,
                });
            return row;
        }
        var unpublished = AddReady("20318", "970168");
        var published = AddReady("363408", "970344");
        AddReady("432090", null);
        db.Add(new CalendarChangeProcess { Id = OctorateLinkActivation.PublicationIdOf(published.Id), OrgId = orgId });
        await db.SaveChangesAsync();
        var jobs = new Mock<IBackgroundJobClient>();

        await PreparationService(db, new Mock<IOctorateApiClient>(MockBehavior.Strict), jobs: jobs.Object).VerifyPendingAsync(CancellationToken.None);

        var queued = jobs.Invocations.Select(call => (Job)call.Arguments[0]).ToList();
        Assert.All(queued, job => Assert.Equal(typeof(OctorateLinkActivation), job.Type));
        Assert.Equal([unpublished.Id], queued.Select(job => (Guid)job.Args[0]));
    }

    [Theory]
    [InlineData("PRO", "PRO")]
    [InlineData("unlisted", "other")]
    public async Task PreparationVerification_UsesTheCreationGrantWhenALegacyPropertyInTheBatchIsRefused(string tier, string reportedTier)
    {
        await using var db = Database();
        var orgId = Guid.NewGuid();
        var master = Guid.NewGuid();
        var batch = Guid.NewGuid();
        OctoratePreparation AddWaitingRow(string accommodation, string? grant)
        {
            var property = AddProperty(db, orgId);
            property.IsActive = property.PublishedOnSite = true;
            var row = new OctoratePreparation
            {
                BatchId = batch,
                OrgId = orgId,
                PropertyId = property.Id,
                Environment = OctorateEnvironment.Test,
                Status = OctoratePreparationStatus.WaitingForLicense,
                AccommodationId = accommodation,
                EncryptedRefreshToken = grant,
                UpdatedAt = DateTime.UtcNow.AddHours(-1),
            };
            db.Add(row);
            return row;
        }
        var created = AddWaitingRow("201", "created-property-test-token");
        var legacy = AddWaitingRow("202", null);
        await db.SaveChangesAsync();

        var ct = CancellationToken.None;
        var scope = new OctorateOrgScope(NullTenantContext.Instance);
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var service = PreparationService(db, api, scope, master);
        api.Setup(c => c.GetPlatformConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        api.Setup(c => c.GetPropertyAsync("201", ct)).ReturnsAsync(() =>
        {
            Assert.Equal((orgId, "201"), (scope.OrgId, scope.PreparationAccommodationId));
            return new OctorateProperty { Id = "201", NetworkAccessEnabled = false };
        });
        api.Setup(c => c.GetAccommodationLicenseAsync("201", ct)).ReturnsAsync(new OctorateLicense(tier, new Dictionary<string, bool>(), 1, null));
        api.Setup(c => c.GetRoomsAsync("201", ct)).ReturnsAsync([new OctorateRoom { Id = "301" }]);
        api.Setup(c => c.GetPropertyAsync("202", ct)).Callback(() =>
        {
            Assert.Equal(master, scope.OrgId);
            Assert.Null(scope.PreparationAccommodationId);
        }).ThrowsAsync(OctorateAuthException.Refused(403));

        await service.VerifyPendingAsync(ct);

        api.Verify(c => c.GetConfigurationAsync(ct), Times.Never);
        api.Verify(c => c.GetPlatformConfigurationAsync(ct), Times.Once);
        Assert.Equal(OctoratePreparationStatus.Ready, created.Status);
        Assert.Equal(reportedTier, created.VerifiedLicenseTier);
        Assert.Equal(403, legacy.LastUpstreamStatusCode);
        var mapping = Assert.Single(await db.OctorateListingMappings.ToListAsync(ct));
        Assert.Equal(("201", "301"), (mapping.OctorateAccommodationId, mapping.OctorateProductId));
    }

    [Fact]
    public async Task PreparationVerification_PreservesTheNetworkAccessCheckWhenUsingAgencyConsent()
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.IsActive = property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.WaitingForLicense,
            AccommodationId = "201",
            EncryptedRefreshToken = "property-creation-grant",
        };
        db.AddRange(row, new OctorateConnection
        {
            OrgId = row.OrgId,
            Environment = row.Environment,
            UsesMasterAccount = true,
            HasManagedConsent = true,
            Status = OctorateConnectionStatus.Connected,
        });
        await db.SaveChangesAsync();
        var ct = CancellationToken.None;
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var service = PreparationService(db, api);
        api.Setup(c => c.GetPlatformConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        api.Setup(c => c.GetPropertyAsync("201", ct)).ReturnsAsync(new OctorateProperty { Id = "201", NetworkAccessEnabled = false });

        await service.VerifySelectionAsync(row.BatchId, row.Id, ct);

        Assert.Equal("octorate_preparation_network_access_disabled", row.ErrorCode);
        Assert.Equal(OctoratePreparationStatus.WaitingForLicense, row.Status);
        Assert.Empty(await db.OctorateListingMappings.ToListAsync(ct));
    }

    [Fact]
    public async Task PreparationVerification_ResumesOnlyTheConsentingAgencyWithItsOwnGrant()
    {
        await using var db = Database();
        var ct = CancellationToken.None;
        var master = Guid.NewGuid();
        var agency = new Organization { Name = "Agency A", Slug = "agency-a" };
        var secondAgency = new Organization { Name = "Agency B", Slug = "agency-b" };
        db.Orgs.AddRange(agency, secondAgency);
        var property = AddProperty(db, agency.Id);
        var secondProperty = AddProperty(db, secondAgency.Id);
        var batch = Guid.NewGuid();
        OctoratePreparation Awaiting(Property home, string id)
        {
            home.IsActive = home.PublishedOnSite = true;
            return new OctoratePreparation
            {
                BatchId = batch,
                PropertyId = home.Id,
                OrgId = home.OrgId,
                Environment = OctorateEnvironment.Test,
                AccommodationId = id,
                Status = OctoratePreparationStatus.WaitingForLicense,
                LastFailedOperation = OctoratePreparationOperation.ReadAccommodation,
                LastUpstreamStatusCode = 403,
                ErrorCode = OctorateAuthException.RefusedCode,
                UpdatedAt = DateTime.UtcNow.AddHours(-1),
            };
        }
        var first = Awaiting(property, "101");
        var second = Awaiting(secondProperty, "102");
        var granted = new OctorateConnection
        {
            OrgId = agency.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctorateConnectionStatus.Connected,
            UsesMasterAccount = true,
            HasManagedConsent = true,
        };
        var otherEnvironment = new OctorateConnection
        {
            OrgId = secondAgency.Id,
            Environment = OctorateEnvironment.Production,
            Status = OctorateConnectionStatus.Connected,
            UsesMasterAccount = true,
            HasManagedConsent = true,
        };
        db.AddRange(first, second, granted, otherEnvironment);
        await db.SaveChangesAsync(ct);

        var scope = new OctorateOrgScope(NullTenantContext.Instance);
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var service = PreparationService(db, api, scope, master);
        void AssertAgencyScope()
        {
            Assert.Equal(agency.Id, scope.OrgId);
            Assert.Equal("101", scope.PreparationAccommodationId);
        }
        api.Setup(c => c.GetConfigurationAsync(ct)).ReturnsAsync(() =>
        {
            Assert.Equal(master, scope.OrgId);
            Assert.Null(scope.PreparationAccommodationId);
            return new OctorateConfiguration("SANDBOX", null, null, null);
        });
        api.Setup(c => c.GetPropertyAsync("101", ct)).ReturnsAsync(() =>
        {
            AssertAgencyScope();
            return new OctorateProperty { Id = "101" };
        });
        api.Setup(c => c.GetAccommodationLicenseAsync("101", ct)).ReturnsAsync(() =>
        {
            AssertAgencyScope();
            return new OctorateLicense("PRO", new Dictionary<string, bool>(), 1, null);
        });
        var rotated = false;
        api.Setup(c => c.GetRoomsAsync("101", ct)).Returns(async () =>
        {
            AssertAgencyScope();
            if (!rotated)
            {
                rotated = true;
                granted.UpdatedAt = granted.UpdatedAt.AddMinutes(1);
                await db.SaveChangesAsync(ct);
            }
            return new[] { new OctorateRoom { Id = "201" } };
        });
        api.Setup(c => c.GetPropertyAsync("102", ct)).Callback(() =>
        {
            Assert.Equal(master, scope.OrgId);
            Assert.Null(scope.PreparationAccommodationId);
        }).ThrowsAsync(OctorateAuthException.Refused(403));

        await service.VerifySelectionsAsync(batch, [first.Id], ct);
        Assert.Equal(OctoratePreparationStatus.WaitingForLicense, first.Status);
        Assert.Empty(await db.OctorateListingMappings.ToListAsync(ct));
        await service.VerifySelectionsAsync(batch, [first.Id], ct);
        await service.VerifySelectionAsync(batch, first.Id, ct);
        api.Verify(c => c.GetPropertyAsync("102", ct), Times.Never);
        await service.VerifyPendingAsync(ct);

        var mapping = Assert.Single(await db.OctorateListingMappings.ToListAsync(ct));
        Assert.Equal((granted.Id, agency.Id, property.Id, "101", "201"),
            (mapping.ConnectionId, mapping.OrgId, mapping.PropertyId, mapping.OctorateAccommodationId, mapping.OctorateProductId));
        Assert.Equal(OctorateMappingStatus.Confirmed, mapping.Status);
        Assert.Equal(OctoratePreparationStatus.Ready, first.Status);
        Assert.Null(first.LastUpstreamStatusCode);
        Assert.Equal(403, second.LastUpstreamStatusCode);
        var view = await service.ViewAsync(batch, ct);
        var firstStaffRow = view.Rows.Single(r => r.Id == first.Id);
        var secondStaffRow = view.Rows.Single(r => r.Id == second.Id);
        Assert.Equal(agency.Name, firstStaffRow.OrganizationName);
        Assert.True(firstStaffRow.CanAuthorizeManagedConsent);
        Assert.Equal(secondAgency.Name, secondStaffRow.OrganizationName);
        Assert.True(secondStaffRow.CanAuthorizeManagedConsent);
        db.OctorateConnections.Add(new OctorateConnection { OrgId = secondAgency.Id, Environment = OctorateEnvironment.Test });
        await db.SaveChangesAsync(ct);
        Assert.False((await service.ViewAsync(batch, ct)).Rows.Single(r => r.Id == second.Id).CanAuthorizeManagedConsent);
        api.Verify(c => c.GetPropertyAsync("101", ct), Times.Exactly(2));
        api.Verify(c => c.GetPropertyAsync("102", ct), Times.Once);
    }

    [Theory]
    [InlineData(false, 403, OctoratePreparationOperation.ReadAccommodation)]
    [InlineData(true, 401, OctoratePreparationOperation.ReadLicense)]
    [InlineData(false, 401, OctoratePreparationOperation.RefreshPropertyToken)]
    public async Task PreparationVerification_PreservesRefusedOperationAndUpstreamStatus(
        bool accommodationRead, int upstreamStatus, OctoratePreparationOperation operation)
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.IsActive = true;
        property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.WaitingForLicense,
            AccommodationId = "101",
            UpdatedAt = DateTime.UtcNow.AddDays(-1),
        };
        db.OctoratePreparations.Add(row);
        await db.SaveChangesAsync();

        var ct = CancellationToken.None;
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        api.Setup(client => client.GetConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        var refused = OctorateAuthException.Refused(upstreamStatus);
        refused.FromPropertyRefresh = operation == OctoratePreparationOperation.RefreshPropertyToken;
        if (accommodationRead)
        {
            api.Setup(client => client.GetPropertyAsync("101", ct)).ReturnsAsync(new OctorateProperty { Id = "101" });
            api.Setup(client => client.GetAccommodationLicenseAsync("101", ct)).ThrowsAsync(refused);
        }
        else
            api.Setup(client => client.GetPropertyAsync("101", ct)).ThrowsAsync(refused);

        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var options = Options.Create(new OctorateOptions { MasterOrganizationId = Guid.NewGuid(), BillingNetworkName = "test-network" });
        var service = new OctoratePreparationService(db, api.Object, Mock.Of<IOctorateOrgScope>(), null!, options, host.Object, TimeProvider.System);

        await service.VerifyPendingAsync(ct);
        db.ChangeTracker.Clear();
        var staff = Assert.Single((await service.ViewAsync(row.BatchId, ct)).Rows);
        Assert.Equal("WaitingForLicense", staff.Status);
        Assert.Equal(OctorateAuthException.RefusedCode, staff.ErrorCode);
        Assert.Equal(operation, staff.LastFailedOperation);
        Assert.Equal(upstreamStatus, staff.LastUpstreamStatusCode);
        Assert.NotNull(staff.LastCheckedAt);
        var owner = Assert.Single(await service.ForHostAsync(new HostScope(property.OrgId), ct));
        Assert.Equal(("AccessRefused", staff.LastCheckedAt), (owner.Reason, owner.LastCheckedAt));
        Assert.Empty(await db.OctorateListingMappings.ToListAsync(ct));
    }

    [Fact]
    public async Task Reconciliation_OnlyOffersMatchingAvailablePropertiesAndChecksTheSelectedIdAgain()
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.IsActive = property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.ReconcileCreation,
        };
        var claimed = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            PropertyId = Guid.NewGuid(),
            Environment = OctorateEnvironment.Test,
            AccommodationId = "known",
        };
        db.OctoratePreparations.AddRange(row, claimed);
        await db.SaveChangesAsync();
        var ct = CancellationToken.None;
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var service = PreparationService(db, api);
        var matching = new OctorateProperty { Id = "one", Name = property.Name, Address = property.Address, City = property.City };
        api.Setup(x => x.GetPropertiesAsync(ct)).ReturnsAsync([
            matching, matching with { Id = "two" }, matching with { Id = "known" },
            matching with { Id = "wrong-address", Address = "Elsewhere" }, matching with { Id = "other-city", City = "Other" },
            matching with { Id = "foreign-network", BillingNetworkName = "unrelated" },
        ]);
        api.Setup(x => x.GetPropertyAsync("one", ct)).ReturnsAsync(matching with { Address = "Changed" });
        api.Setup(x => x.GetPropertyAsync("two", ct)).ReturnsAsync(matching with { Id = "two" });

        var options = await service.GetOptionsAsync(row.BatchId, row.Id, ct);
        Assert.Equal(["one", "two"], options.Items.Select(x => x.Id));
        Assert.Equal(property.Address, options.Items[0].Address);
        row.CandidateAccommodationIdsJson = """["one","two"]""";
        await db.SaveChangesAsync(ct);
        Assert.Equal("two", Assert.Single((await service.GetOptionsAsync(row.BatchId, row.Id, ct)).Items).Id);
        api.Verify(x => x.GetPropertiesAsync(ct), Times.Once);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetOptionsAsync(claimed.BatchId, row.Id, ct));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.ReconcileAsync(row.BatchId, row.Id, "one", ct));
        Assert.Null(row.AccommodationId);
        await service.ReconcileAsync(row.BatchId, row.Id, "two", ct);
        await service.ReconcileAsync(row.BatchId, row.Id, "two", ct);
        Assert.Equal("two", row.AccommodationId);
        Assert.Null(row.CandidateAccommodationIdsJson);
        Assert.Equal(OctoratePreparationStatus.WaitingForLicense, row.Status);
        Assert.Empty(await db.OctorateListingMappings.ToListAsync(ct));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Preparation_OnlyAcceptsAndVerifiesRealRoomsForTheKnownAccommodation(bool agencyConsent, bool provisioned)
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.IsActive = property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            PropertyId = property.Id,
            OrgId = property.OrgId,
            Environment = OctorateEnvironment.Test,
            AccommodationId = "property",
            EncryptedRefreshToken = provisioned ? "property-test-grant" : null,
            Status = OctoratePreparationStatus.WaitingForLicense,
        };
        if (agencyConsent)
            db.OctorateConnections.Add(new OctorateConnection
            {
                OrgId = row.OrgId,
                Environment = OctorateEnvironment.Test,
                UsesMasterAccount = true,
                HasManagedConsent = true,
                Status = OctorateConnectionStatus.Connected,
            });
        db.OctoratePreparations.Add(row);
        await db.SaveChangesAsync();
        var ct = CancellationToken.None;
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var master = Guid.NewGuid();
        var scope = new OctorateOrgScope(NullTenantContext.Instance);
        var service = PreparationService(db, api, scope, master);
        var usePreparation = agencyConsent || provisioned;
        if (provisioned)
            api.Setup(x => x.GetPlatformConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        api.Setup(x => x.GetPropertyAsync("property", ct)).ReturnsAsync(new OctorateProperty { Id = "property", NetworkAccessEnabled = true });
        api.Setup(x => x.GetAccommodationLicenseAsync("property", ct)).ReturnsAsync(new OctorateLicense("PRO", new Dictionary<string, bool>(), 2, null));
        api.Setup(x => x.GetRoomsAsync("property", ct)).Callback(() =>
        {
            Assert.Equal(usePreparation ? row.OrgId : master, scope.OrgId);
            Assert.Equal(usePreparation ? "property" : null, scope.PreparationAccommodationId);
        }).ReturnsAsync([
            new OctorateRoom { Id = "east", Name = "East" }, new OctorateRoom { Id = "west", Name = "West" },
            new OctorateRoom { Id = "rate", Name = property.Name, DerivedFromId = "east" },
        ]);

        await service.VerifySelectionAsync(row.BatchId, row.Id, ct);
        Assert.Equal(OctoratePreparationStatus.NeedsReview, row.Status);
        Assert.Empty(await db.OctorateListingMappings.ToListAsync(ct));
        Assert.Equal(["east", "west"], (await service.GetOptionsAsync(row.BatchId, row.Id, ct)).Items.Select(x => x.Id));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SelectRoomAsync(row.BatchId, row.Id, "rate", ct));
        await service.SelectRoomAsync(row.BatchId, row.Id, "west", ct);
        api.Setup(x => x.GetRoomsAsync("property", ct)).Callback(() =>
        {
            Assert.Equal(usePreparation ? row.OrgId : master, scope.OrgId);
            Assert.Equal(usePreparation ? "property" : null, scope.PreparationAccommodationId);
        }).ReturnsAsync([]);
        await service.VerifySelectionAsync(row.BatchId, row.Id, ct);
        Assert.Equal(OctoratePreparationStatus.NeedsReview, row.Status);
        Assert.Null(row.ProductCreationRequestedAt);
        api.Setup(x => x.GetRoomsAsync("property", ct)).Callback(() =>
        {
            Assert.Equal(usePreparation ? row.OrgId : master, scope.OrgId);
            Assert.Equal(usePreparation ? "property" : null, scope.PreparationAccommodationId);
        }).ReturnsAsync([new OctorateRoom { Id = "west" }]);
        await service.SelectRoomAsync(row.BatchId, row.Id, "west", ct);
        await service.VerifySelectionAsync(row.BatchId, row.Id, ct);
        await service.SelectRoomAsync(row.BatchId, row.Id, "west", ct);
        Assert.Equal(OctoratePreparationStatus.Ready, row.Status);
        Assert.Equal("west", Assert.Single(await db.OctorateListingMappings.ToListAsync(ct)).OctorateProductId);
        if (provisioned)
        {
            api.Verify(x => x.GetPlatformConfigurationAsync(ct), Times.AtLeastOnce);
            api.Verify(x => x.GetConfigurationAsync(ct), Times.Never);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaffRoomOptions_ReadsTheRecordedPropertyWhenTheOperatorBelongsToADifferentOrg(bool provisioned)
    {
        await using var db = Database();
        var property = AddProperty(db, Guid.NewGuid());
        property.IsActive = property.PublishedOnSite = true;
        var row = new OctoratePreparation
        {
            BatchId = Guid.NewGuid(),
            PropertyId = property.Id,
            OrgId = property.OrgId,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.NeedsReview,
            ErrorCode = "octorate_preparation_product_required",
            AccommodationId = "301",
            EncryptedRefreshToken = provisioned ? "property-test-grant" : null,
        };
        db.Add(row);
        if (!provisioned)
            db.Add(new OctorateConnection
            {
                OrgId = row.OrgId,
                Environment = row.Environment,
                UsesMasterAccount = true,
                HasManagedConsent = true,
                Status = OctorateConnectionStatus.Connected,
            });
        await db.SaveChangesAsync();

        var master = Guid.NewGuid();
        var ct = CancellationToken.None;
        using var staffServices = new ServiceCollection()
            .AddScoped(_ => new StaffReadTenant())
            .AddScoped<IBackgroundTenantScope>(sp => sp.GetRequiredService<StaffReadTenant>())
            .AddScoped<IOctorateOrgScope>(sp => new OctorateOrgScope(sp.GetRequiredService<StaffReadTenant>()))
            .AddScoped<IOctorateApiClient>(sp =>
            {
                var reading = sp.GetRequiredService<IOctorateOrgScope>();
                var client = new Mock<IOctorateApiClient>(MockBehavior.Strict);
                client.Setup(c => c.GetConfigurationAsync(ct)).ReturnsAsync(() =>
                {
                    Assert.Equal(master, reading.OrgId);
                    return new OctorateConfiguration("SANDBOX", null, null, null);
                });
                client.Setup(c => c.GetRoomsAsync("301", ct)).ReturnsAsync(() =>
                {
                    Assert.Equal(row.OrgId, reading.OrgId);
                    Assert.Equal("301", reading.PreparationAccommodationId);
                    return new[] { new OctorateRoom { Id = "401" } };
                });
                return client.Object;
            }).BuildServiceProvider();
        var adminOrg = Guid.NewGuid();
        var caller = new OctorateOrgScope(Mock.Of<ITenantContext>(t => t.FilterEnabled && t.OrgId == adminOrg));
        var host = Mock.Of<IHostEnvironment>(h => h.EnvironmentName == "Staging");
        var partner = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        partner.Setup(c => c.GetPlatformConfigurationAsync(ct)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        var service = new OctoratePreparationService(db, partner.Object, caller, null!,
            Options.Create(new OctorateOptions { MasterOrganizationId = master, BillingNetworkName = "network" }), host, TimeProvider.System,
            staffServices.GetRequiredService<IServiceScopeFactory>());

        await service.SelectRoomAsync(row.BatchId, row.Id, "401", ct);

        Assert.Equal("401", row.ProductSelectionId);
        Assert.Equal(adminOrg, caller.OrgId);
    }

    private sealed class StaffReadTenant : IBackgroundTenantScope, ITenantContext
    {
        public Guid? OrgId { get; private set; }
        public bool FilterEnabled => true;
        public void EnterOrg(Guid orgId) => OrgId = orgId;
    }

    private static OctoratePreparationService PreparationService(AppDbContext db, Mock<IOctorateApiClient> api,
        IOctorateOrgScope? scope = null, Guid? master = null, TimeProvider? clock = null, IBackgroundJobClient? jobs = null)
    {
        api.Setup(x => x.GetConfigurationAsync(CancellationToken.None)).ReturnsAsync(new OctorateConfiguration("SANDBOX", null, null, null));
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        return new OctoratePreparationService(db, api.Object, scope ?? Mock.Of<IOctorateOrgScope>(), null!,
            Options.Create(new OctorateOptions { MasterOrganizationId = master ?? Guid.NewGuid(), BillingNetworkName = "network" }), host.Object, clock ?? TimeProvider.System,
            jobs: jobs);
    }

    private static AppDbContext Database() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static Property AddProperty(AppDbContext db, Guid orgId)
    {
        var property = new Property
        {
            OrgId = orgId,
            OwnerId = "owner",
            Name = "Lario Suite",
            Address = "Via del Lago 1",
            City = "Brienno",
            PostalCode = "22010",
            Country = "IT",
            Currency = "EUR",
            PhotoUrls = ["https://example.test/photo.jpg"],
            MaxGuests = 2,
            Beds = 1,
            CinCode = "IT015146A12HOLV2MZ",
        };
        db.Properties.Add(property);
        return property;
    }
}
