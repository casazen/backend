using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class StayLifecycleServiceTests
{
    private static readonly DateTime October1 = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime October3 = new(2026, 10, 3, 0, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IAlloggiatiWebService> _alloggiati = new();
    private readonly Mock<IAlloggiatiReportScheduler> _alloggiatiScheduler = new();
    private readonly Mock<IServiceRequestService> _serviceRequests = new();

    public StayLifecycleServiceTests()
    {
        _alloggiati.Setup(a => a.IsStayDataCompleteAsync(It.IsAny<Guid>())).ReturnsAsync(true);
    }

    [Theory]
    [InlineData("15:42", 8, 7)]
    [InlineData("15:42", 13, 41)]
    [InlineData("10:00", 12, 59)]
    public async Task ArrivalBeforeLocalThreshold_LeavesStayConfirmedAcrossAllPaths(string expected, int hour, int minute)
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);
        (await db.Bookings.SingleAsync()).ExpectedArrivalTime = expected;
        (await db.Properties.SingleAsync()).CheckInFrom = new TimeOnly(15, 0);
        await db.SaveChangesAsync();
        var service = CreateService(db, new DateTimeOffset(2026, 10, 1, hour, minute, 0, TimeSpan.Zero));

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => service.RegisterArrivalAsync(booking.Id));
        Assert.Equal(BookingErrorCodes.ArrivalTooEarly, error.Code);
        Assert.Null(await service.RegisterArrivalAutomaticallyAsync(booking.Id));
        await Assert.ThrowsAsync<DomainRuleException>(() => service.StartCheckOutAsync(booking.Id, true));
        await Assert.ThrowsAsync<DomainRuleException>(() => service.CheckOutAsync(booking.Id, new StayCheckOut(true)));
        var stay = await ReloadAsync(db, booking.Id);
        Assert.Equal(BookingStatus.Confirmed, stay.Status);
        Assert.Null(stay.ArrivedAt);
        Assert.Null(stay.CheckoutWizardStartedAt);
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(booking.Id), Times.Never);
    }

    [Fact]
    public async Task CodeProperty_RequiresCurrentReleaseAndHostConfirmationAtExpectedTime()
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);
        (await db.Bookings.SingleAsync()).ExpectedArrivalTime = "15:42";
        var now = October1.AddHours(13).AddMinutes(42);
        var service = CreateService(db, new DateTimeOffset(now));
        db.PropertyAccessCodes.Add(new PropertyAccessCode
        {
            OrgId = booking.OrgId,
            PropertyId = booking.PropertyId,
            UpdatedAt = now.AddMinutes(-2),
            EncryptedCode = "test"
        });
        AccessCodeReleaseLog Release(string channel, DateTime time) => new()
        {
            BookingId = booking.Id,
            OrgId = booking.OrgId,
            Channel = channel,
            ReleasedAt = time
        };
        db.AccessCodeReleaseLogs.AddRange(Release(AccessCodeReleaseChannels.Operator, now),
            Release(AccessCodeReleaseChannels.ArrivalPortal, now.AddMinutes(-3)));
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainConflictException>(() => service.RegisterArrivalAsync(booking.Id));
        Assert.Equal(BookingErrorCodes.AccessCodePending, error.Code);
        Assert.Null(await service.CheckOutAutomaticallyAsync(booking.Id, true));
        Assert.Null((await ReloadAsync(db, booking.Id)).ArrivedAt);
        db.AccessCodeReleaseLogs.Add(Release(AccessCodeReleaseChannels.ArrivalPortal, now));
        await db.SaveChangesAsync();
        Assert.Null(await service.RegisterArrivalAutomaticallyAsync(booking.Id));
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(booking.Id), Times.Never);

        var result = await service.RegisterArrivalAsync(booking.Id);
        Assert.Equal(now, result.Booking.ArrivedAt);
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(booking.Id), Times.Once);
    }

    [Fact]
    public async Task RegisterArrivalAsync_AtDefaultCheckInTimeInRome_ChecksInWithTheArrivalTimeAndSchedulesAlloggiati()
    {
        var now = new DateTimeOffset(2026, 10, 1, 13, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var result = await CreateService(db, now).RegisterArrivalAsync(booking.Id);

        Assert.Equal(BookingStatus.CheckedIn, result.Booking.Status);
        Assert.True(result.GuestDataComplete);
        Assert.Equal(now.UtcDateTime, result.Booking.ArrivedAt);
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(booking.Id), Times.Once);
        Assert.Equal(BookingStatus.CheckedIn, (await ReloadAsync(db, booking.Id)).Status);
    }

    [Fact]
    public async Task RegisterArrivalAsync_LateEveningInRomeBeforeTheCheckInDay_Throws422AndSchedulesNothing()
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            CreateService(db, new DateTimeOffset(2026, 9, 30, 21, 30, 0, TimeSpan.Zero)).RegisterArrivalAsync(booking.Id));

        Assert.Equal(BookingErrorCodes.ArrivalTooEarly, error.Code);
        Assert.Equal("01/10/2026", Assert.Single(error.MessageArgs));
        Assert.Equal(BookingStatus.Confirmed, (await ReloadAsync(db, booking.Id)).Status);
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task RegisterArrivalAsync_OnTheCheckOutDay_ChecksInWithoutAnArrivalTime()
    {
        var now = new DateTimeOffset(2026, 10, 3, 19, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var result = await CreateService(db, now).RegisterArrivalAsync(booking.Id);

        Assert.Equal(BookingStatus.CheckedIn, result.Booking.Status);
        Assert.Null(result.Booking.ArrivedAt);
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(booking.Id), Times.Once);
    }

    [Fact]
    public async Task RegisterArrivalAsync_DayAfterTheCheckOutDay_Throws422()
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            CreateService(db, new DateTimeOffset(2026, 10, 3, 22, 30, 0, TimeSpan.Zero)).RegisterArrivalAsync(booking.Id));

        Assert.Equal(BookingErrorCodes.ArrivalAfterDeparture, error.Code);
    }

    [Theory]
    [InlineData(BookingStatus.CheckedIn, BookingErrorCodes.AlreadyCheckedIn)]
    [InlineData(BookingStatus.Pending, BookingErrorCodes.NotConfirmed)]
    [InlineData(BookingStatus.Cancelled, BookingErrorCodes.NotConfirmed)]
    [InlineData(BookingStatus.CheckedOut, BookingErrorCodes.NotConfirmed)]
    public async Task RegisterArrivalAsync_BookingNotConfirmed_Throws409AndSchedulesNothing(BookingStatus status, string code)
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, status, October1, October3);

        var error = await Assert.ThrowsAsync<DomainConflictException>(() =>
            CreateService(db, new DateTimeOffset(2026, 10, 2, 10, 0, 0, TimeSpan.Zero)).RegisterArrivalAsync(booking.Id));

        Assert.Equal(code, error.Code);
        Assert.Equal(status, (await ReloadAsync(db, booking.Id)).Status);
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task RegisterArrivalAsync_IncompleteGuestData_ChecksInAndSaysTheDataAreIncomplete()
    {
        _alloggiati.Setup(a => a.IsStayDataCompleteAsync(It.IsAny<Guid>())).ReturnsAsync(false);
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var result = await CreateService(db, new DateTimeOffset(2026, 10, 1, 15, 0, 0, TimeSpan.Zero)).RegisterArrivalAsync(booking.Id);

        Assert.Equal(BookingStatus.CheckedIn, result.Booking.Status);
        Assert.False(result.GuestDataComplete);
    }

    [Fact]
    public async Task RegisterArrivalAsync_AlloggiatiSchedulingFails_KeepsTheArrival()
    {
        _alloggiatiScheduler.Setup(s => s.EnsureScheduledAsync(It.IsAny<Guid>())).ThrowsAsync(new TimeoutException("hangfire"));
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var result = await CreateService(db, new DateTimeOffset(2026, 10, 1, 15, 0, 0, TimeSpan.Zero)).RegisterArrivalAsync(booking.Id);

        Assert.Equal(BookingStatus.CheckedIn, (await ReloadAsync(db, result.Booking.Id)).Status);
    }

    [Fact]
    public async Task CheckOutAsync_CheckedInStay_ClosesIt()
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.CheckedIn, October1, October3);

        var closed = await CreateService(db, new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero))
            .CheckOutAsync(booking.Id, new StayCheckOut(RegisterArrival: false));

        Assert.Equal(BookingStatus.CheckedOut, closed.Status);
        Assert.Equal(BookingStatus.CheckedOut, (await ReloadAsync(db, booking.Id)).Status);
    }

    [Fact]
    public async Task CheckOutAsync_ConfirmedWithoutRegisterArrival_Throws409AndChangesNothing()
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var error = await Assert.ThrowsAsync<DomainConflictException>(() =>
            CreateService(db, new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero))
                .CheckOutAsync(booking.Id, new StayCheckOut(RegisterArrival: false)));

        Assert.Equal(BookingErrorCodes.ArrivalNotRegistered, error.Code);
        Assert.Equal(BookingStatus.Confirmed, (await ReloadAsync(db, booking.Id)).Status);
    }

    [Fact]
    public async Task CheckOutAsync_BeforeTheCheckInDay_Throws422()
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            CreateService(db, new DateTimeOffset(2026, 9, 29, 9, 0, 0, TimeSpan.Zero))
                .CheckOutAsync(booking.Id, new StayCheckOut(RegisterArrival: true)));

        Assert.Equal(BookingErrorCodes.CheckOutTooEarly, error.Code);
    }

    [Fact]
    public async Task CheckOutAsync_TurnoverRequestRefused_Throws422AndKeepsTheStayOpen()
    {
        _serviceRequests
            .Setup(s => s.CreateAsync(It.IsAny<CreateServiceRequestCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DomainRuleException(
                ServiceRequestErrorCodes.SupplierInactive, ServiceRequestErrorCodes.SupplierInactiveMessageKey));
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.CheckedIn, October1, October3);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            CreateService(db, new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero)).CheckOutAsync(
                booking.Id,
                new StayCheckOut(false, new StayTurnoverRequest("auth0|host", Guid.NewGuid(), null, null))));

        Assert.Equal(BookingErrorCodes.TurnoverRequestInvalid, error.Code);
        Assert.Equal(BookingStatus.CheckedIn, (await ReloadAsync(db, booking.Id)).Status);
        _serviceRequests.Verify(
            s => s.CreateAsync(It.Is<CreateServiceRequestCommand>(c => c.BookingId == booking.Id && c.Category == "cleaning"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(false, false, false, BookingErrorCodes.CheckInPending)]
    [InlineData(false, true, true, BookingErrorCodes.CheckInPending)]
    [InlineData(true, false, true, BookingErrorCodes.CheckInPending)]
    [InlineData(true, true, false, BookingErrorCodes.IdentityPending)]
    [InlineData(true, true, true, null)]
    [InlineData(true, true, false, null, true)]
    [InlineData(false, false, false, null, true)]
    [InlineData(false, false, false, BookingErrorCodes.CheckInPending, false, true)]
    [InlineData(true, true, false, BookingErrorCodes.IdentityPending, false, true)]
    public async Task ArrivalWithIdentification_RequiresCompletedSessionAllGuestsAndCurrentApproval(
        bool completed, bool completeData, bool approved, string? errorCode, bool inPerson = false, bool demo = false)
    {
        await using var db = CreateDb();
        var booking = await SeedAsync(db, BookingStatus.Confirmed, October1, October3);
        CommercialTestWorkspace.Activate(await db.Orgs.SingleAsync(), "identification");
        db.StayGuests.Add(StayGuest.FromBooker(booking, await db.Guests.SingleAsync()));
        db.GuestCheckInSessions.Add(new GuestCheckInSession
        {
            OrgId = booking.OrgId,
            BookingId = booking.Id,
            IdentityChoice = inPerson || demo ? null : "automatic",
            Status = completed ? GuestCheckInSessionStatus.Completo : GuestCheckInSessionStatus.InCompilazione,
        });
        if (approved)
            db.BiometricVerificationLogs.Add(new BiometricVerificationLog
            {
                OrgId = booking.OrgId,
                BookingId = booking.Id,
                GuestId = booking.GuestId,
                Outcome = BiometricOutcome.Accept,
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _alloggiati.Setup(a => a.IsStayDataCompleteAsync(booking.Id)).ReturnsAsync(completeData);
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.CheckInIdentityVerification)).Returns(true);
        var site = new DemoBookingSite();
        if (demo)
            site.Enable(booking.OrgId, [booking.PropertyId]);
        var service = new StayLifecycleService(db, _alloggiati.Object, _alloggiatiScheduler.Object, _serviceRequests.Object,
            NullLogger<StayLifecycleService>.Instance, new FixedTimeProvider(new DateTimeOffset(October1.AddHours(16))),
            configuration: CommercialTestWorkspace.Configuration, features: flags.Object, demoSite: site);

        if (inPerson)
        {
            Assert.Null(await service.RegisterArrivalAutomaticallyAsync(booking.Id));
            var arrival = await service.RegisterArrivalAsync(booking.Id);
            Assert.Equal(BookingStatus.CheckedIn, arrival.Booking.Status);
            return;
        }

        if (errorCode is null)
        {
            Assert.NotNull(await service.RegisterArrivalAutomaticallyAsync(booking.Id));
            Assert.Equal(BookingStatus.CheckedIn, (await ReloadAsync(db, booking.Id)).Status);
            return;
        }

        Assert.Null(await service.RegisterArrivalAutomaticallyAsync(booking.Id));
        var error = await Assert.ThrowsAsync<DomainConflictException>(() => service.RegisterArrivalAsync(booking.Id));
        Assert.Equal(errorCode, error.Code);
        Assert.Equal(BookingStatus.Confirmed, (await ReloadAsync(db, booking.Id)).Status);
        _alloggiatiScheduler.Verify(s => s.EnsureScheduledAsync(It.IsAny<Guid>()), Times.Never);
    }

    private StayLifecycleService CreateService(AppDbContext db, DateTimeOffset utcNow) =>
        new(
            db,
            _alloggiati.Object,
            _alloggiatiScheduler.Object,
            _serviceRequests.Object,
            NullLogger<StayLifecycleService>.Instance,
            new FixedTimeProvider(utcNow));

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<Booking> SeedAsync(
        AppDbContext db,
        BookingStatus status,
        DateTime checkIn,
        DateTime checkOut)
    {
        var org = CommercialTestWorkspace.Activate(new OrgEntity { Name = "Org", Slug = $"org-{Guid.NewGuid():N}" });
        var property = new Property
        {
            OrgId = org.Id,
            OwnerId = "auth0|host",
            Name = "Casa Test",
            Address = "Via Roma 1",
            City = "Roma",
            Timezone = "Europe/Rome",
        };
        var guest = new Guest
        {
            OrgId = org.Id,
            FirstName = "Anna",
            LastName = "Verdi",
            Email = $"anna-{Guid.NewGuid():N}@test.com",
        };
        var booking = new Booking
        {
            PropertyId = property.Id,
            OrgId = org.Id,
            GuestId = guest.Id,
            CheckInDate = checkIn,
            CheckOutDate = checkOut,
            NumberOfGuests = 1,
            Status = status,
            Source = BookingSource.Manual,
        };
        db.AddRange(org, property, guest, booking);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return booking;
    }

    private static async Task<Booking> ReloadAsync(AppDbContext db, Guid bookingId) =>
        await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == bookingId);
}
