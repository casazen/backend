using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CheckInWizardServiceTests
{
    private static readonly Guid OrgA = Guid.Parse("6a1f0c2e-3b4d-4e5f-8a9b-0c1d2e3f4a51");
    private static readonly Guid OrgB = Guid.Parse("8c3e2a4b-5d6f-4a7b-9c8d-1e2f3a4b5c62");

    private static readonly FixedTimeProvider Clock = new(new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero));

    private static readonly DateTime CheckIn = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CheckInWizard_RegionFieldsAskedOnlyWhenRequired_Test()
    {
        var guest = CompleteGuest();
        Assert.Null(guest.TourismType);
        Assert.Null(guest.TravelWay);

        Assert.DoesNotContain(Issues(guest, []), i => i.Code == CheckInIssueCodes.GuestFieldRequired);

        // The region requires the kind of tourism: the empty field is a warning (the ISTAT statistic never holds the guests back from the police
        // communication, see CheckInWizard_ARegionStatisticalField_IsAWarning_AndTheHostCanStillConfirmAndSend_Test), and only that field.
        var required = Issues(guest, [IstatGuestFieldLists.TourismTypeField]);
        var issue = Assert.Single(required, i => i.Code == CheckInIssueCodes.GuestFieldRequired);
        Assert.Equal("tourismType", issue.Field);
        Assert.Equal(guest.Position, issue.Position);
        Assert.False(issue.Blocking);
        Assert.DoesNotContain(required, i => i.Field == "travelWay");

        guest.TourismType = "holiday";
        Assert.DoesNotContain(Issues(guest, [IstatGuestFieldLists.TourismTypeField]), i => i.Code == CheckInIssueCodes.GuestFieldRequired);

        // An expired document is a warning, never a block.
        guest.DocumentExpiresOn = DateOnly.FromDateTime(CheckIn).AddDays(-1);
        var expired = Assert.Single(Issues(guest, []), i => i.Code == CheckInIssueCodes.DocumentExpired);
        Assert.False(expired.Blocking);
    }

    /// <summary>
    /// A statistical field the region requires (ISTAT) never keeps the guests of a stay from going to the channel manager, which sends the police
    /// communication on (E21/F01/US01/T01, post-merge review): the Alloggiati communication is a legal obligation with a deadline, the statistic is not, and
    /// CasaZen does not pass the field to the channel manager. The wizard warns, the host can still confirm, the guests are sent, and the step it suggests is
    /// not «guests». The rule is <c>CheckInReadinessRules.SendBlockers</c>, the one of the automatic send too (a proof for it is in
    /// <c>OctorateGuestAutoSendTests</c>).
    /// </summary>
    [Fact]
    public async Task CheckInWizard_ARegionStatisticalField_IsAWarning_AndTheHostCanStillConfirmAndSend_Test()
    {
        await using var db = NewDb($"wizard-istat-warning-{Guid.NewGuid():N}", null);
        await db.Database.EnsureCreatedAsync();
        db.Comuni.Add(Como());
        var booking = await SeedStayAsync(db, OrgA);
        var property = await db.Properties.SingleAsync(p => p.Id == booking.PropertyId);
        property.ComuneIstatCode = "013075";
        var row = await db.IstatRegionRules.SingleAsync(r => r.RegionIstatCode == "03");
        row.RequiredGuestFields = IstatGuestFieldLists.TourismTypeField;
        await db.SaveChangesAsync();

        var guest = CompleteGuest();
        guest.BookingId = booking.Id;
        guest.OrgId = OrgA;
        var octorate = new Mock<ICheckInOctorateSyncService>();
        var wizard = Wizard(db, [guest], octorate);

        var state = await wizard.GetStateAsync(booking.Id, CancellationToken.None);
        var issue = Assert.Single(state.Issues, i => i.Code == CheckInIssueCodes.GuestFieldRequired);
        Assert.Equal(("tourismType", false), (issue.Field, issue.Blocking));
        Assert.Empty(CheckInReadinessRules.SendBlockers(state.Issues));
        Assert.NotEqual(CheckInWizardSteps.Guests, state.SuggestedStep);

        // The host confirms: nothing stops it, the guests go to the channel manager, and the warning is still there for the host to read.
        var confirmation = await wizard.ConfirmAsync(booking.Id, "auth0|host-a", CancellationToken.None);
        octorate.Verify(o => o.SendGuestsAsync(booking.Id, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains(confirmation.State.Issues, i => i is { Code: CheckInIssueCodes.GuestFieldRequired, Blocking: false });
    }

    [Fact]
    public void CheckInReadiness_SendBlockers_NeverCountTheStatisticalFieldOfARegion_Test()
    {
        var missing = new CheckInIssue(0, CheckInIssueCodes.GuestFieldMissing, "lastName", true);
        var required = new CheckInIssue(0, CheckInIssueCodes.GuestFieldRequired, "tourismType", Blocking: false);
        var requiredAsBlocking = required with { Blocking = true };
        var warning = new CheckInIssue(0, CheckInIssueCodes.DocumentExpired, "documentExpiresOn", false);

        Assert.Equal([missing], CheckInReadinessRules.SendBlockers([missing, required, requiredAsBlocking, warning]));
        Assert.Empty(CheckInReadinessRules.SendBlockers([required, requiredAsBlocking, warning]));

        // Only the warning of the region is left: the host is not sent back to the guests, and the send is the next thing to do (a mirrored stay not sent yet).
        var step = CheckInWizardService.SuggestedStep(
            savedGuests: 1, [required, requiredAsBlocking], tax: null, octorateReceivesGuests: true, new OctorateCheckInView(true, [], []), StayAttendance.Expected);
        Assert.Equal(CheckInWizardSteps.Send, step);
        Assert.Equal(
            CheckInWizardSteps.Guests,
            CheckInWizardService.SuggestedStep(
                savedGuests: 1, [missing, required], tax: null, octorateReceivesGuests: true, new OctorateCheckInView(true, [], []), StayAttendance.Expected));
    }

    [Theory]
    [InlineData("lastName", CheckInWizardSteps.Guests)]
    [InlineData(CheckInReadinessRules.FieldResidence, CheckInWizardSteps.Documents)]
    [InlineData(CheckInReadinessRules.FieldResidenceComune, CheckInWizardSteps.Documents)]
    [InlineData(CheckInReadinessRules.FieldResidenceCountry, CheckInWizardSteps.Documents)]
    public void SuggestedStep_AMissingResidence_IsAskedWithTheDocument(string field, string expected)
    {
        var step = CheckInWizardService.SuggestedStep(
            savedGuests: 1, [new CheckInIssue(0, CheckInIssueCodes.GuestFieldMissing, field, true)], tax: null, octorateReceivesGuests: false,
            new OctorateCheckInView(true, [], []), StayAttendance.Expected);

        Assert.Equal(expected, step);
    }

    [Theory]
    [InlineData("ca test 001", null)]
    [InlineData("", CheckInIssueCodes.GuestFieldMissing)]
    [InlineData("CA TEST /001", CheckInIssueCodes.DocumentNumberInvalid)]
    public void ChecksDistinguishMissingInvalidAndValidDocumentNumbers(string number, string? expectedIssue)
    {
        var guest = CompleteGuest();
        guest.DocumentNumber = number;

        var issues = Issues(guest, []).Where(i => i.Field == AlloggiatiRecordRules.FieldDocumentNumber);
        if (expectedIssue is null)
            Assert.Empty(issues);
        else
            Assert.Equal(expectedIssue, Assert.Single(issues).Code);
    }

    [Fact]
    public async Task CheckInWizard_State_AsksTheFieldsOfTheRegionTable_Test()
    {
        // The statistical fields of the wizard are the ones of the row of the ISTAT region table of the comune of the property (E21/F01/US01/T01).
        await using var db = NewDb($"wizard-istat-{Guid.NewGuid():N}", null);
        await db.Database.EnsureCreatedAsync();
        db.Comuni.Add(Como());
        var booking = await SeedStayAsync(db, OrgA);
        var property = await db.Properties.SingleAsync(p => p.Id == booking.PropertyId);
        property.ComuneIstatCode = "013075";
        await db.SaveChangesAsync();

        Assert.Empty((await Wizard(db).GetStateAsync(booking.Id, CancellationToken.None)).RequiredGuestFields);

        var row = await db.IstatRegionRules.SingleAsync(r => r.RegionIstatCode == "03");
        row.RequiredGuestFields = IstatGuestFieldLists.TourismTypeField;
        await db.SaveChangesAsync();
        Assert.Equal([IstatGuestFieldLists.TourismTypeField], (await Wizard(db).GetStateAsync(booking.Id, CancellationToken.None)).RequiredGuestFields);

        property.ComuneIstatCode = null;
        await db.SaveChangesAsync();
        Assert.Empty((await Wizard(db).GetStateAsync(booking.Id, CancellationToken.None)).RequiredGuestFields);
    }

    [Fact]
    public async Task CheckInWizard_OtherOrganizationBooking_NotFound_Test()
    {
        var databaseName = $"checkin-wizard-{Guid.NewGuid():N}";
        Guid bookingId;
        await using (var seed = NewDb(databaseName, null))
            bookingId = (await SeedStayAsync(seed, OrgA)).Id;

        await using (var dbB = NewDb(databaseName, new FixedTenant(OrgB)))
        {
            var wizard = Wizard(dbB);
            var lifecycle = Lifecycle(dbB);
            await Assert.ThrowsAsync<NotFoundException>(() => wizard.GetStateAsync(bookingId, CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => wizard.SaveGuestsAsync(bookingId, [], "auth0|host-b", CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => wizard.ConfirmAsync(bookingId, "auth0|host-b", CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => lifecycle.MarkNoShowAsync(bookingId, CancellationToken.None));
        }

        await using (var check = NewDb(databaseName, null))
            Assert.Null((await check.Bookings.SingleAsync(b => b.Id == bookingId)).NoShowAt);

        await using var dbA = NewDb(databaseName, new FixedTenant(OrgA));
        var state = await Wizard(dbA).GetStateAsync(bookingId, CancellationToken.None);
        Assert.Equal(bookingId, state.Booking.BookingId);
        Assert.Equal(StayAttendance.Expected, state.Attendance);
        var marked = await Lifecycle(dbA).MarkNoShowAsync(bookingId, CancellationToken.None);
        Assert.NotNull(marked.NoShowAt);
    }

    [Fact]
    public async Task StayLifecycle_NoShowRefusedAfterAlloggiatiSent_Test()
    {
        var sentCases = new Func<Booking, object>[]
        {
            b => Report(b, AlloggiatiWebStatus.Inviato),
            b => Report(b, AlloggiatiWebStatus.InviatoManualmente),
            b => Attempt(b, AlloggiatiAttemptStatus.Sending),
            b => Attempt(b, AlloggiatiAttemptStatus.Accepted),
            b => Attempt(b, AlloggiatiAttemptStatus.PartiallyAccepted),
        };
        foreach (var sent in sentCases)
        {
            await using var db = NewDb($"no-show-{Guid.NewGuid():N}", null);
            var booking = await SeedStayAsync(db, OrgA);
            db.Add(sent(booking));
            await db.SaveChangesAsync();

            var refused = await Assert.ThrowsAsync<DomainConflictException>(() => Lifecycle(db).MarkNoShowAsync(booking.Id, CancellationToken.None));

            Assert.Equal(CheckInReadinessRules.NoShowAlloggiatiSentCode, refused.Code);
            Assert.Null((await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).NoShowAt);
        }

        await using var open = NewDb($"no-show-{Guid.NewGuid():N}", null);
        var stay = await SeedStayAsync(open, OrgA);
        open.Add(Report(stay, AlloggiatiWebStatus.DaInviareManualmente));
        open.Add(Attempt(stay, AlloggiatiAttemptStatus.Rejected));
        await open.SaveChangesAsync();

        var first = await Lifecycle(open).MarkNoShowAsync(stay.Id, CancellationToken.None);
        var markedAt = first.NoShowAt;
        var again = await Lifecycle(open).MarkNoShowAsync(stay.Id, CancellationToken.None);
        Assert.NotNull(markedAt);
        Assert.Equal(markedAt, again.NoShowAt);
        Assert.Equal(BookingStatus.Confirmed, again.Status);
    }

    [Fact]
    public void CheckInWizard_AlloggiatiNext_NoShowOrInactiveStay_SendsNobodyToThePortal_Test()
    {
        var sender = new PropertySenderInfo(
            Guid.NewGuid(), OrgA, ComplianceSenderType.Manual, ComplianceSenderType.Manual, SenderSource.DefaultNotConnected, true, null, null);

        AlloggiatiStatusInfo Status(AlloggiatiWebStatus status) =>
            new(Guid.NewGuid(), status, null, null, null, CheckIn.AddDays(1), false, 24, false, false);

        Assert.Equal(
            CheckInAlloggiatiNextStep.Manual,
            CheckInWizardService.AlloggiatiNext(sender, Status(AlloggiatiWebStatus.DaInviareManualmente), StayAttendance.Expected).Step);

        foreach (var attendance in new[] { StayAttendance.NoShow, StayAttendance.Inactive })
        {
            Assert.Equal(
                CheckInAlloggiatiNextStep.NotApplicable,
                CheckInWizardService.AlloggiatiNext(sender, Status(AlloggiatiWebStatus.DaInviareManualmente), attendance).Step);
        }

        Assert.Equal(
            CheckInAlloggiatiNextStep.NotApplicable,
            CheckInWizardService.AlloggiatiNext(sender, Status(AlloggiatiWebStatus.NotDue), StayAttendance.Expected).Step);
    }

    [Fact]
    public async Task StayLifecycle_LateArrivalAfterANoShow_ClearsTheMark_AndTheStayOwesItsCommunicationAgain_Test()
    {
        await using var db = NewDb($"late-arrival-{Guid.NewGuid():N}", null);
        var booking = await SeedStayAsync(db, OrgA);
        var lifecycle = Lifecycle(db);

        var marked = await lifecycle.MarkNoShowAsync(booking.Id, CancellationToken.None);
        Assert.NotNull(marked.NoShowAt);
        Assert.Equal(StayAttendance.NoShow, CheckInAttendance.Of(marked));
        Assert.False(AlloggiatiStatusRules.IsDue(marked));

        var arrival = await lifecycle.RegisterArrivalAsync(booking.Id, CancellationToken.None);

        Assert.Null(arrival.Booking.NoShowAt);
        Assert.Equal(BookingStatus.CheckedIn, arrival.Booking.Status);
        Assert.Equal(StayAttendance.Arrived, CheckInAttendance.Of(arrival.Booking));
        Assert.True(AlloggiatiStatusRules.IsDue(arrival.Booking));
        Assert.Null((await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).NoShowAt);
    }

    [Fact]
    public async Task NoShow_AutomaticArrival_PrepaidStayKeepsPaymentAndHistoryIncludingALateActualArrival()
    {
        await using var db = NewDb($"automatic-{Guid.NewGuid():N}", new FixedTenant(OrgA));
        var (stay, lifecycle, _) = await AutomaticArrivalAsync(db);
        db.Payments.Add(new Payment
        {
            BookingId = stay.Id,
            OrgId = OrgA,
            Status = PaymentStatus.Completed,
            Amount = 200m,
            CreatedAt = CheckIn.AddDays(-1),
            ProcessedAt = CheckIn.AddDays(-1),
            Method = PaymentMethod.CreditCard,
        });
        db.Add(Report(stay, AlloggiatiWebStatus.DaInviareManualmente));
        await db.SaveChangesAsync();

        var wizard = Wizard(db, timed: true);
        Assert.True((await wizard.GetStateAsync(stay.Id, default)).Capabilities.CanMarkNoShow);
        var marked = await lifecycle.MarkNoShowAsync(stay.Id);
        var markedAt = marked.NoShowAt;
        Assert.Equal(BookingStatus.Confirmed, marked.Status);
        Assert.NotNull(markedAt);
        Assert.Null(marked.ArrivedAt);
        Assert.Equal(markedAt, (await lifecycle.MarkNoShowAsync(stay.Id)).NoShowAt);
        Assert.False((await wizard.GetStateAsync(stay.Id, default)).Capabilities.CanMarkNoShow);
        Assert.Null(await lifecycle.RegisterArrivalAutomaticallyAsync(stay.Id));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(e => e.EventType == DomainEventType.BookingNoShowMarked));
        Assert.Equal(0m, (await db.Payments.SingleAsync()).RefundedAmount);
        Assert.Empty(await db.PaymentRefunds.ToListAsync());
        Assert.False(AlloggiatiStatusRules.IsDue(marked));

        var arrived = (await lifecycle.RegisterArrivalAsync(stay.Id)).Booking;
        Assert.Null(arrived.NoShowAt);
        Assert.NotNull(arrived.ArrivedAt);
        Assert.True(AlloggiatiStatusRules.IsDue(arrived));
        await Assert.ThrowsAsync<DomainConflictException>(() => lifecycle.MarkNoShowAsync(stay.Id));
        var history = await new BookingTimelineService(db, Clock).GetAsync(stay.Id, false, includeOperations: true);
        Assert.Contains(history!, x => x.Kind == BookingTimelineKind.Arrived && x.Data.Actor == "System");
        Assert.Contains(history!, x => x.Kind == BookingTimelineKind.NoShowMarked && x.Data.Actor == "Host");
        Assert.Contains(history!, x => x.Kind == BookingTimelineKind.Arrived && x.Data.Actor == "Host");
    }

    [Theory]
    [InlineData("feature-off")]
    [InlineData("manual")]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("not-dispatched")]
    [InlineData("changed-arrival")]
    [InlineData("different-org")]
    [InlineData("access")]
    [InlineData("guest")]
    [InlineData("checkout")]
    [InlineData("sent")]
    [InlineData("sending")]
    [InlineData("to-verify")]
    [InlineData("receipt-pending")]
    [InlineData("channel")]
    [InlineData("tourist-tax")]
    [InlineData("payment")]
    [InlineData("card-pending")]
    [InlineData("early-paid")]
    [InlineData("early-paid-flag-off")]
    [InlineData("next-day")]
    public async Task NoShow_AutomaticArrival_RequiresMatchingEvidenceAndNoDownstreamAction(string reason)
    {
        await using var db = NewDb($"automatic-{Guid.NewGuid():N}", null);
        var (stay, _, row) = await AutomaticArrivalAsync(db);
        switch (reason)
        {
            case "manual": row.PayloadJson = row.PayloadJson.Replace("System", "Host", StringComparison.Ordinal); break;
            case "missing": db.Remove(row); break;
            case "corrupt": row.PayloadJson = "{"; break;
            case "not-dispatched": row.DispatchedAt = null; break;
            case "changed-arrival": stay.ArrivedAt = stay.ArrivedAt!.Value.AddMinutes(2); break;
            case "different-org": row.OrgId = OrgB; break;
            case "access": db.Add(new AccessCodeReleaseLog { BookingId = stay.Id, OrgId = OrgA, Channel = "email" }); break;
            case "guest":
                var guest = CompleteGuest();
                guest.OrgId = OrgA;
                guest.BookingId = stay.Id;
                db.Add(guest);
                break;
            case "checkout": stay.CheckoutWizardStartedAt = Clock.GetUtcNow().UtcDateTime; break;
            case "sent": db.Add(Report(stay, AlloggiatiWebStatus.InviatoManualmente)); break;
            case "sending": db.Add(Attempt(stay, AlloggiatiAttemptStatus.Sending)); break;
            case "to-verify": db.Add(Attempt(stay, AlloggiatiAttemptStatus.ToVerify)); break;
            case "receipt-pending": db.Add(Report(stay, AlloggiatiWebStatus.SentReceiptPending)); break;
            case "channel": stay.OctorateReservationId = "test"; break;
            case "tourist-tax": db.Add(new StayTouristTax { OrgId = OrgA, BookingId = stay.Id, CollectedAmount = 5 }); break;
            case "early-paid":
            case "early-paid-flag-off":
                db.Add(new GuestHostExtraOrder
                {
                    OrgId = OrgA,
                    BookingId = stay.Id,
                    CreatedAt = CheckIn.AddDays(-1),
                    Amount = 25m,
                    Status = GuestHostExtraStatus.Paid,
                    AgreedCalendar = GuestHostExtraCalendar.EarlyCheckIn,
                    AgreedTime = new TimeOnly(11, 0),
                });
                break;
            case "payment":
            case "card-pending":
                db.Add(new Payment
                {
                    OrgId = OrgA,
                    BookingId = stay.Id,
                    Method = PaymentMethod.CreditCard,
                    Amount = 200m,
                    CreatedAt = CheckIn.AddDays(-1),
                    ProcessedAt = stay.ArrivedAt,
                    Status = reason == "payment" ? PaymentStatus.Completed : PaymentStatus.Processing,
                });
                break;
        }
        await db.SaveChangesAsync();

        var timed = reason is not ("feature-off" or "early-paid-flag-off");
        var clock = reason == "next-day" ? new FixedTimeProvider(Clock.GetUtcNow().AddDays(1)) : Clock;
        Assert.False((await Wizard(db, timed: timed, clock: clock).GetStateAsync(stay.Id, default)).Capabilities.CanMarkNoShow);
        await Assert.ThrowsAsync<DomainConflictException>(() => Lifecycle(db, timed, clock).MarkNoShowAsync(stay.Id));
        var stored = await db.Bookings.AsNoTracking().SingleAsync();
        Assert.Equal(BookingStatus.CheckedIn, stored.Status);
        Assert.NotNull(stored.ArrivedAt);
        Assert.Null(stored.NoShowAt);
        Assert.False(await db.OutboxEvents.AnyAsync(e => e.EventType == DomainEventType.BookingNoShowMarked));
    }

    private static async Task<(Booking Stay, StayLifecycleService Service, OutboxEvent Row)> AutomaticArrivalAsync(AppDbContext db)
    {
        var stay = await SeedStayAsync(db, OrgA);
        var lifecycle = Lifecycle(db, timed: true);
        Assert.NotNull(await lifecycle.RegisterArrivalAutomaticallyAsync(stay.Id));
        var row = await db.OutboxEvents.SingleAsync(e => e.EventType == DomainEventType.CheckInCompleted);
        row.DispatchedAt = Clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return (stay, lifecycle, row);
    }

    private static IReadOnlyList<CheckInIssue> Issues(StayGuest guest, IReadOnlyCollection<string> requiredFields) =>
        CheckInReadinessRules.Evaluate(new CheckInReadinessInput(
            [guest], null, DateOnly.FromDateTime(CheckIn), DeclaredGuests: 1, OctorateReceivesGuests: false, requiredFields));

    private static StayGuest CompleteGuest() => new()
    {
        Position = 0,
        Type = StayGuestType.SingleGuest,
        FirstName = "Ospite",
        LastName = "Di Prova",
        Gender = Gender.Female,
        DateOfBirth = new DateTime(1988, 4, 12, 0, 0, 0, DateTimeKind.Utc),
        BornInItaly = true,
        BirthComuneName = "Roma",
        BirthProvince = "RM",
        CitizenshipName = "Italia",
        ResidenceInItaly = true,
        ResidenceComuneName = "Roma",
        DocumentType = GuestDocumentType.IdentityCard,
        DocumentNumber = "CATEST001",
        DocumentIssuePlaceName = "Roma",
        DocumentExpiresOn = new DateOnly(2031, 1, 1),
    };

    private static AppDbContext NewDb(string databaseName, ITenantContext? tenant) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(databaseName).Options, tenant);

    private static async Task<Booking> SeedStayAsync(AppDbContext db, Guid orgId)
    {
        var property = new Property
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            OwnerId = "auth0|host-a",
            Name = "Casa Test",
            Address = "Via Test 1",
            City = "Roma",
            MaxGuests = 4,
        };
        var booker = new Guest { Id = Guid.NewGuid(), OrgId = orgId, FirstName = "Anna", LastName = "Bianchi", Email = "anna@example.com" };
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            PropertyId = property.Id,
            GuestId = booker.Id,
            CheckInDate = CheckIn,
            CheckOutDate = CheckIn.AddDays(2),
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            NumberOfGuests = 1,
            BasePrice = 200m,
            TotalPrice = 200m,
        };
        db.AddRange(property, booker, booking);
        await db.SaveChangesAsync();
        return booking;
    }

    private static AlloggiatiWebReport Report(Booking booking, AlloggiatiWebStatus status) => new()
    {
        BookingId = booking.Id,
        OrgId = booking.OrgId,
        GuestId = booking.GuestId,
        Status = status,
    };

    private static AlloggiatiSendAttempt Attempt(Booking booking, AlloggiatiAttemptStatus status) => new()
    {
        OrgId = booking.OrgId,
        BookingId = booking.Id,
        PropertyId = booking.PropertyId,
        AccountKey = Guid.NewGuid(),
        Mode = AlloggiatiMode.Live,
        Status = status,
        Trigger = "test",
        SnapshotHash = new string('0', AlloggiatiSendAttempt.SnapshotHashLength),
        GuestCount = 1,
        LeaseExpiresAt = CheckIn.AddHours(1),
        ReservedAt = CheckIn,
    };

    private static StayLifecycleService Lifecycle(AppDbContext db, bool timed = false, TimeProvider? clock = null)
    {
        var settings = new Mock<IBookingFlowSettingsService>();
        settings.Setup(s => s.GetAsync(OrgA, It.IsAny<CancellationToken>())).ReturnsAsync(BookingFlowRules.Defaults(2, 7));
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.BookingFlowAgreedTimes)).Returns(timed);
        return new(
            db,
            Mock.Of<IAlloggiatiWebService>(),
            Mock.Of<IAlloggiatiReportScheduler>(),
            Mock.Of<IServiceRequestService>(),
            NullLogger<StayLifecycleService>.Instance,
            clock ?? Clock,
            domainEvents: new DomainEventRecorder(db, new FixedTenant(OrgA), clock ?? Clock),
            flowSettings: settings.Object,
            features: flags.Object);
    }

    private static Comune Como() => new()
    {
        IstatCode = "013075",
        Name = "Como",
        DisplayName = "Como",
        NormalizedName = "como",
        SearchText = "como",
        ProvinceCode = "CO",
        RegionIstatCode = "03",
        RegionName = "Lombardia",
    };

    /// <summary>
    /// The wizard over <paramref name="db"/>: the services it composes answer for the registered <paramref name="guests"/> (none by default), never sent;
    /// <paramref name="octorate"/> is the channel manager's sync, whose send answers «not applicable».
    /// </summary>
    private static CheckInWizardService Wizard(AppDbContext db, IReadOnlyList<StayGuest>? guests = null,
        Mock<ICheckInOctorateSyncService>? octorate = null, bool timed = false, TimeProvider? clock = null)
    {
        var stayGuests = new Mock<IStayGuestService>();
        stayGuests
            .Setup(s => s.GetForBookingAsync(It.IsAny<Booking>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(guests ?? Array.Empty<StayGuest>());
        var codeTables = new Mock<IAlloggiatiCodeTableService>();
        codeTables
            .Setup(c => c.LoadCodeBookAsync(It.IsAny<IEnumerable<StayGuest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AlloggiatiCodeBook.Empty);
        var tax = new Mock<IStayTouristTaxService>();
        tax
            .Setup(t => t.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DomainRuleException(StayTouristTaxService.NotCalculableCode, "TouristTaxNotCalculable"));
        octorate ??= new Mock<ICheckInOctorateSyncService>();
        octorate
            .Setup(o => o.GetStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctorateCheckInView(false, [], []));
        octorate
            .Setup(o => o.SendGuestsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctorateCheckInSendResult(OctorateCheckInSendState.NotApplicable, null, false, [], false));
        var senders = new Mock<IPropertySenderStore>();
        senders
            .Setup(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid propertyId, CancellationToken _) => new PropertySenderInfo(
                propertyId, OrgA, ComplianceSenderType.Manual, ComplianceSenderType.Manual, SenderSource.DefaultNotConnected, true, null, null));
        var alloggiati = new Mock<IAlloggiatiWebService>();
        alloggiati
            .Setup(a => a.GetStatusAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new AlloggiatiStatusInfo(
                id, AlloggiatiWebStatus.DaInviare, null, null, null, CheckIn.AddDays(1), false, 24, false, false));
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.BookingFlowAgreedTimes)).Returns(timed);

        return new CheckInWizardService(
            db,
            stayGuests.Object,
            codeTables.Object,
            tax.Object,
            octorate.Object,
            senders.Object,
            alloggiati.Object,
            Mock.Of<IAlloggiatiReportScheduler>(),
            flags.Object,
            Microsoft.Extensions.Options.Options.Create(new OctorateOptions()),
            NullLogger<CheckInWizardService>.Instance,
            clock ?? Clock);
    }

    private sealed class FixedTenant(Guid orgId) : ITenantContext
    {
        public Guid? OrgId { get; } = orgId;

        public bool FilterEnabled => true;
    }
}
