using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Octorate;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public sealed class OctorateLinkActivationTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task ReadyPreparation_OpensItsRoomToTheCalendarPublishesOneYearOnceAndQueuesTheBookingImport()
    {
        await using var db = Database();
        var (preparation, property) = AddLinked(db, "970168");
        await db.SaveChangesAsync();
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var open = false;
        api.Setup(c => c.GetRoomsAsync("20318", Ct)).ReturnsAsync(() =>
            [new OctorateRoom { Id = "970168", InCalendar = open, InManualReservations = open }]);
        api.Setup(c => c.OpenRoomToCalendarAsync("20318", "970168", Ct)).Callback(() => open = true).Returns(Task.CompletedTask);
        api.Setup(c => c.GetAccommodationLicenseAsync("20318", Ct))
            .ReturnsAsync(new OctorateLicense("ENTERPRISE", new Dictionary<string, bool> { ["chat"] = false }, 0, null));
        var recorder = new Mock<ICalendarChangeRecorder>(MockBehavior.Strict);
        IReadOnlyCollection<CalendarWindow>? published = null;
        recorder.Setup(r => r.RecordAsync(CalendarChangeKind.Publication, It.IsAny<IReadOnlyCollection<CalendarWindow>>(), null,
                It.IsAny<string?>(), Ct, It.IsAny<Guid?>(), null))
            .ReturnsAsync((CalendarChangeKind _, IReadOnlyCollection<CalendarWindow> windows, string? _, string? _, CancellationToken _, Guid? id,
                IReadOnlyDictionary<Guid, CalendarSendOutcome>? _) =>
            {
                published = windows;
                var process = new CalendarChangeProcess { Id = id!.Value, OrgId = property.OrgId, State = CalendarChangeState.Queued };
                db.CalendarChangeProcesses.Add(process);
                return new CalendarChangeRecord(process, []);
            });
        var jobs = new Mock<IBackgroundJobClient>();
        var entered = new List<Guid>();
        var activation = Activation(db, api, recorder, jobs, entered);

        await activation.RunAsync(preparation.Id, Ct);
        await activation.RunAsync(preparation.Id, Ct);

        var window = Assert.Single(published!);
        Assert.Equal((property.Id, new DateOnly(2026, 12, 4), new DateOnly(2027, 12, 3)), (window.PropertyId, window.From, window.To));
        api.Verify(c => c.OpenRoomToCalendarAsync("20318", "970168", Ct), Times.Once);
        recorder.Verify(r => r.RecordAsync(It.IsAny<CalendarChangeKind>(), It.IsAny<IReadOnlyCollection<CalendarWindow>>(), It.IsAny<string?>(),
            It.IsAny<string?>(), Ct, It.IsAny<Guid?>(), It.IsAny<IReadOnlyDictionary<Guid, CalendarSendOutcome>?>()), Times.Once);
        Assert.True(await db.CalendarChangeProcesses.AnyAsync(p => p.Id == OctorateLinkActivation.PublicationIdOf(preparation.Id)));
        jobs.Verify(j => j.Create(It.Is<Job>(job => job.Type == typeof(CalendarChangeProcessJob)), It.IsAny<IState>()), Times.Once);
        jobs.Verify(j => j.Create(It.Is<Job>(job => job.Type == typeof(OctorateBookingImportJob)
            && job.Method.Name == nameof(OctorateBookingImportJob.ExecuteLinkedPropertyAsync)), It.IsAny<IState>()), Times.Exactly(2));
        jobs.Verify(j => j.Create(It.Is<Job>(job => job.Type == typeof(OctorateListingAutoSyncJob)
            && job.Method.Name == nameof(OctorateListingAutoSyncJob.ExecutePropertyAsync)), It.IsAny<IState>()), Times.Exactly(2));
        Assert.All(entered, org => Assert.Equal(property.OrgId, org));
    }

    [Fact]
    public async Task PreparationWithoutConfirmedRoom_ActivatesNothing()
    {
        await using var db = Database();
        var (preparation, _) = AddLinked(db, null);
        await db.SaveChangesAsync();
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var recorder = new Mock<ICalendarChangeRecorder>(MockBehavior.Strict);
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);

        await Activation(db, api, recorder, jobs, []).RunAsync(preparation.Id, Ct);

        Assert.Empty(await db.CalendarChangeProcesses.ToListAsync());
    }

    [Fact]
    public async Task RefusedRoomUpdate_StillPublishesTheCalendar()
    {
        await using var db = Database();
        var (preparation, property) = AddLinked(db, "970168");
        await db.SaveChangesAsync();
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        api.Setup(c => c.GetRoomsAsync("20318", Ct)).ReturnsAsync([new OctorateRoom { Id = "970168", InCalendar = false }]);
        api.Setup(c => c.OpenRoomToCalendarAsync("20318", "970168", Ct)).ThrowsAsync(OctorateAuthException.Refused(403));
        api.Setup(c => c.GetAccommodationLicenseAsync("20318", Ct)).ThrowsAsync(OctorateAuthException.Refused(403));
        var recorder = new Mock<ICalendarChangeRecorder>();
        recorder.Setup(r => r.RecordAsync(CalendarChangeKind.Publication, It.IsAny<IReadOnlyCollection<CalendarWindow>>(), null,
                It.IsAny<string?>(), Ct, It.IsAny<Guid?>(), null))
            .ReturnsAsync(new CalendarChangeRecord(new CalendarChangeProcess { OrgId = property.OrgId, State = CalendarChangeState.Applied }, []));

        await Activation(db, api, recorder, new Mock<IBackgroundJobClient>(), []).RunAsync(preparation.Id, Ct);

        recorder.Verify(r => r.RecordAsync(CalendarChangeKind.Publication, It.IsAny<IReadOnlyCollection<CalendarWindow>>(), null,
            It.IsAny<string?>(), Ct, OctorateLinkActivation.PublicationIdOf(preparation.Id), null), Times.Once);
    }

    private static (OctoratePreparation Preparation, Property Property) AddLinked(AppDbContext db, string? room)
    {
        var property = new Property { OrgId = Guid.NewGuid(), Name = "URBAN RESIDENCE 06", Address = "Via Test 1", IsActive = true };
        var connection = new OctorateConnection
        {
            OrgId = property.OrgId,
            Environment = OctorateEnvironment.Test,
            UsesMasterAccount = true,
            Status = OctorateConnectionStatus.Connected,
        };
        var preparation = new OctoratePreparation
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.Ready,
            AccommodationId = "20318",
            EncryptedRefreshToken = "creation-test",
        };
        db.AddRange(property, connection, preparation, new OctorateListingMapping
        {
            OrgId = property.OrgId,
            ConnectionId = connection.Id,
            PropertyId = property.Id,
            OctorateAccommodationId = "20318",
            OctorateProductId = room,
            Status = OctorateMappingStatus.Confirmed,
        });
        return (preparation, property);
    }

    private static OctorateLinkActivation Activation(AppDbContext db, Mock<IOctorateApiClient> api, Mock<ICalendarChangeRecorder> recorder,
        Mock<IBackgroundJobClient> jobs, List<Guid> entered)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateConnector)).Returns(true);
        var tenant = new Mock<IBackgroundTenantScope>();
        tenant.Setup(t => t.EnterOrg(It.IsAny<Guid>())).Callback<Guid>(entered.Add);
        var host = Mock.Of<IHostEnvironment>(h => h.EnvironmentName == "Staging");
        return new OctorateLinkActivation(db, api.Object, new OctorateOrgScope(NullTenantContext.Instance), tenant.Object, recorder.Object,
            flags.Object, Options.Create(new OctorateCalendarOptions()), host,
            new FixedTimeProvider(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero)), NullLogger<OctorateLinkActivation>.Instance, jobs.Object);
    }

    private static AppDbContext Database() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
