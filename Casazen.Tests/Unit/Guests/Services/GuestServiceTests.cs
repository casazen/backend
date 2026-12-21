using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class GuestServiceTests
{
    private static readonly Guid OrgId = Guid.Parse("00000000-0000-0000-0000-0000000000aa");

    private static readonly HostScope Scope = new(OrgId);

    private static readonly DateTimeOffset Now = new(2026, 9, 23, 22, 30, 0, TimeSpan.Zero);
    private static readonly DateTime RomeToday = new(2026, 9, 24, 0, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IGuestRepository> _mockRepository;
    private readonly Mock<IGdprService> _mockGdprService;
    private readonly GuestService _service;

    public GuestServiceTests()
    {
        _mockRepository = new Mock<IGuestRepository>();
        _mockGdprService = new Mock<IGdprService>();
        _service = new GuestService(
            _mockRepository.Object,
            _mockGdprService.Object,
            new FixedTimeProvider(Now),
            new Mock<ILogger<GuestService>>().Object);
    }

    [Fact]
    public async Task GetGuestAsync_WithGuestOfOrg_ReturnsGuest()
    {
        var guestId = Guid.NewGuid();
        var guest = new Guest { Id = guestId, OrgId = OrgId, FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" };
        _mockRepository.Setup(x => x.GetByIdInScopeAsync(Scope, guestId, It.IsAny<CancellationToken>())).ReturnsAsync(guest);

        var result = await _service.GetGuestAsync(Scope, guestId);

        Assert.NotNull(result);
        Assert.Equal(guestId, result.Id);
        _mockRepository.Verify(x => x.GetByIdAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task GetGuestAsync_WithGuestNotInOrg_ReturnsNull()
    {
        var guestId = Guid.NewGuid();
        _mockRepository.Setup(x => x.GetByIdInScopeAsync(Scope, guestId, It.IsAny<CancellationToken>())).ReturnsAsync((Guest?)null);

        var result = await _service.GetGuestAsync(Scope, guestId);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetGuestsPageAsync_ForwardsOrgSearchAndPage()
    {
        IReadOnlyList<Guest> guests = [new Guest { Id = Guid.NewGuid(), OrgId = OrgId, FirstName = "John" }];
        _mockRepository
            .Setup(x => x.GetPageAsync(Scope, "John", 2, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync((guests, 11));

        var (items, total) = await _service.GetGuestsPageAsync(Scope, "John", 2, 10);

        Assert.Single(items);
        Assert.Equal(11, total);
    }

    [Fact]
    public async Task CreateGuestAsync_WithNewEmail_CreatesGuestInCallerOrg()
    {
        var guest = new Guest { FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" };
        _mockRepository.Setup(x => x.ExistsByEmailAsync(OrgId, guest.Email, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Guest>())).ReturnsAsync((Guest g) => g);

        var result = await _service.CreateGuestAsync(OrgId, guest);

        Assert.Equal(OrgId, result.OrgId);
        _mockRepository.Verify(x => x.AddAsync(It.Is<Guest>(g => g.OrgId == OrgId)), Times.Once);
    }

    [Fact]
    public async Task CreateGuestAsync_WithEmailOfSameOrg_ThrowsDomainConflict()
    {
        var guest = new Guest { FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" };
        _mockRepository.Setup(x => x.ExistsByEmailAsync(OrgId, guest.Email, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var exception = await Assert.ThrowsAsync<DomainConflictException>(() => _service.CreateGuestAsync(OrgId, guest));

        Assert.Equal("guest_email_exists", exception.Code);
        Assert.Equal("GuestEmailAlreadyExists", exception.MessageKey);
        Assert.DoesNotContain(guest.Email, exception.Message);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
    }

    [Fact]
    public async Task CreateGuestSnapshotAsync_WithOrg_DoesNotCheckEmailUniqueness()
    {
        var guest = new Guest { OrgId = OrgId, FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" };
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Guest>())).ReturnsAsync(guest);

        var result = await _service.CreateGuestSnapshotAsync(guest);

        Assert.Equal(guest.Email, result.Email);
        _mockRepository.Verify(x => x.ExistsByEmailAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Once);
    }

    [Fact]
    public async Task CreateGuestSnapshotAsync_WithoutOrg_ThrowsArgumentException()
    {
        var guest = new Guest { FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" };

        await Assert.ThrowsAsync<ArgumentException>(() => _service.CreateGuestSnapshotAsync(guest));
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
    }

    [Fact]
    public async Task UpdateGuestAsync_WithExistingGuest_ReturnsUpdatedGuest()
    {
        var guest = new Guest { Id = Guid.NewGuid(), OrgId = OrgId, FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" };
        _mockRepository.Setup(x => x.ExistsAsync(guest.Id)).ReturnsAsync(true);
        _mockRepository.Setup(x => x.UpdateAsync(It.IsAny<Guest>())).ReturnsAsync(guest);

        var result = await _service.UpdateGuestAsync(guest);

        Assert.Equal(guest.Id, result.Id);
        _mockRepository.Verify(x => x.UpdateAsync(It.IsAny<Guest>()), Times.Once);
    }

    [Fact]
    public async Task UpdateGuestAsync_WithNonExistentGuest_ThrowsNotFoundException()
    {
        var guest = new Guest { Id = Guid.NewGuid(), OrgId = OrgId, FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" };
        _mockRepository.Setup(x => x.ExistsAsync(guest.Id)).ReturnsAsync(false);

        var exception = await Assert.ThrowsAsync<NotFoundException>(() => _service.UpdateGuestAsync(guest));

        Assert.Equal("guest_not_found", exception.Code);
        _mockRepository.Verify(x => x.UpdateAsync(It.IsAny<Guest>()), Times.Never);
    }

    [Fact]
    public async Task DeleteGuestAsync_GuestWithoutReferences_DeletesStoredFilesThenRow()
    {
        var guestId = SetupGuestInOrg();
        _mockRepository.Setup(x => x.GetUsageAsync(guestId, RomeToday, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GuestUsage(HasReferences: false, HasOpenBookings: false));

        var result = await _service.DeleteGuestAsync(Scope, guestId);

        Assert.Equal(GuestDeletionResult.Deleted, result);
        _mockRepository.Verify(x => x.DeleteAsync(guestId), Times.Once);
        _mockGdprService.Verify(
            x => x.EraseStoredFilesBeforeRemovalAsync(OrgId, guestId, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockGdprService.Verify(
            x => x.EraseGuestDataAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeleteGuestAsync_GuestWithPastBookings_SoftDeletesAndAnonymizesInsteadOfRemovingRow()
    {
        var guestId = SetupGuestInOrg();
        _mockRepository.Setup(x => x.GetUsageAsync(guestId, RomeToday, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GuestUsage(HasReferences: true, HasOpenBookings: false));

        var result = await _service.DeleteGuestAsync(Scope, guestId);

        Assert.Equal(GuestDeletionResult.Anonymized, result);
        _mockRepository.Verify(x => x.DeleteAsync(It.IsAny<Guid>()), Times.Never);
        _mockGdprService.Verify(
            x => x.EraseGuestDataAsync(OrgId, guestId, GuestService.HostDeletionReason, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DeleteGuestAsync_GuestWithOpenBooking_ThrowsDomainConflict()
    {
        var guestId = SetupGuestInOrg();
        _mockRepository.Setup(x => x.GetUsageAsync(guestId, RomeToday, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GuestUsage(HasReferences: true, HasOpenBookings: true));

        var exception = await Assert.ThrowsAsync<DomainConflictException>(() => _service.DeleteGuestAsync(Scope, guestId));

        Assert.Equal("guest_has_open_bookings", exception.Code);
        _mockRepository.Verify(x => x.DeleteAsync(It.IsAny<Guid>()), Times.Never);
        _mockGdprService.Verify(
            x => x.EraseGuestDataAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeleteGuestAsync_GuestNotInOrg_ThrowsNotFoundWithoutTouchingIt()
    {
        var guestId = Guid.NewGuid();
        _mockRepository.Setup(x => x.GetByIdInScopeAsync(Scope, guestId, It.IsAny<CancellationToken>())).ReturnsAsync((Guest?)null);

        var exception = await Assert.ThrowsAsync<NotFoundException>(() => _service.DeleteGuestAsync(Scope, guestId));

        Assert.Equal("guest_not_found", exception.Code);
        _mockRepository.Verify(x => x.GetUsageAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRepository.Verify(x => x.DeleteAsync(It.IsAny<Guid>()), Times.Never);
    }

    private Guid SetupGuestInOrg()
    {
        var guestId = Guid.NewGuid();
        _mockRepository
            .Setup(x => x.GetByIdInScopeAsync(Scope, guestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Guest { Id = guestId, OrgId = OrgId, FirstName = "John", LastName = "Doe", Email = "john.doe@example.com" });
        return guestId;
    }

    [Fact]
    public async Task GetGuestListAsync_WithAGroupTheCallerDoesNotSee_IsNotFound()
    {
        var segments = new Mock<Casazen.Core.Crm.Contracts.IGuestSegmentMembership>();
        segments.Setup(x => x.ProfileIdsAsync(It.IsAny<HostScope>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IQueryable<Guid>?)null);
        var service = new GuestService(
            _mockRepository.Object, _mockGdprService.Object, new FixedTimeProvider(Now), new Mock<ILogger<GuestService>>().Object, segments.Object);
        var query = ListQuery(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<NotFoundException>(() => service.GetGuestListAsync(Scope, query));

        Assert.Equal("segment_not_found", error.Code);
        _mockRepository.Verify(
            x => x.GetListPageAsync(It.IsAny<HostScope>(), It.IsAny<Casazen.Core.Guests.Contracts.GuestListQuery>(), It.IsAny<DateTime>(),
                It.IsAny<IQueryable<Guid>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetGuestListAsync_WithAGroup_PassesItsProfilesToTheList()
    {
        var segmentId = Guid.NewGuid();
        var profiles = new[] { Guid.NewGuid() }.AsQueryable();
        var segments = new Mock<Casazen.Core.Crm.Contracts.IGuestSegmentMembership>();
        segments.Setup(x => x.ProfileIdsAsync(Scope, segmentId, It.IsAny<CancellationToken>())).ReturnsAsync(profiles);
        var service = new GuestService(
            _mockRepository.Object, _mockGdprService.Object, new FixedTimeProvider(Now), new Mock<ILogger<GuestService>>().Object, segments.Object);
        var query = ListQuery(segmentId);
        var empty = new Casazen.Core.Guests.Contracts.GuestListPage([], 0, new Casazen.Core.Guests.Contracts.GuestListCounts(0, 0, 0, 0, 0));
        _mockRepository.Setup(x => x.GetListPageAsync(Scope, query, RomeToday, profiles, It.IsAny<CancellationToken>())).ReturnsAsync(empty);

        var page = await service.GetGuestListAsync(Scope, query);

        Assert.Same(empty, page);
    }

    private static Casazen.Core.Guests.Contracts.GuestListQuery ListQuery(Guid segmentId) => new(
        null, Casazen.Core.Guests.Contracts.GuestListStatus.All, null, null, null, Casazen.Core.Guests.Contracts.GuestListSort.Recent, 1, 20,
        SearchContacts: true, SegmentId: segmentId);
}
