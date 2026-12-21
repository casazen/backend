using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class ArrivalIdentityTodoPostgresTests
{
    [PostgresFact]
    public Task ArrivalTimeReached_DeliversCodeAndKeepsTheTaskUntilCheckInAndIdentityAreComplete() =>
        VerifyArrivalAsync(early: false);

    [PostgresFact]
    public Task PaidEarlyArrival_UsesAgreedTimeForAccessDeliveryAndFollowUpWhenNewAgreementsDisabled() =>
        VerifyArrivalAsync(early: true);

    private static async Task VerifyArrivalAsync(bool early)
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var world = await HostScopeScenario.SeedAsync(db);
        var dueAt = new DateTime(2026, 12, 12, 14, 0, 0, DateTimeKind.Utc).AddMinutes(early ? -90 : 0);
        var clock = new FakeTimeProvider(dueAt.AddMinutes(-1));
        var flags = new TestFeatureFlags(FeatureFlags.CheckInFollowUp, FeatureFlags.CheckInIdentityVerification, FeatureFlags.ScheduledArrivalAccess);
        var property = await db.Properties.SingleAsync(p => p.Id == world.Granted.Id);
        property.Timezone = "Europe/Zurich";
        property.CheckInFrom = new TimeOnly(15, 0);
        db.PropertyAccessCodes.Add(new PropertyAccessCode { OrgId = world.OrgId, PropertyId = property.Id, EncryptedCode = "8426" });

        Booking SeedArrival(Guid propertyId, bool operatorReview = false)
        {
            var guest = new Guest
            {
                OrgId = world.OrgId,
                FirstName = "Anna",
                LastName = "Verdi",
                Email = $"guest-{Guid.NewGuid():N}@example.test",
            };
            db.Guests.Add(guest);
            var booking = new Booking
            {
                OrgId = world.OrgId,
                PropertyId = propertyId,
                GuestId = guest.Id,
                CheckInDate = clock.TodayInRome(),
                CheckOutDate = clock.TodayInRome().AddDays(3),
                NumberOfGuests = 1,
                Status = BookingStatus.Confirmed,
            };
            db.Bookings.Add(booking);
            db.GuestCheckInSessions.Add(new GuestCheckInSession
            {
                BookingId = booking.Id,
                OrgId = world.OrgId,
                TokenHash = Guid.NewGuid().ToString("N"),
                Status = GuestCheckInSessionStatus.InCompilazione,
                LinkEmailStatus = GuestCheckInLinkEmailStatus.Failed,
                CreatedAt = dueAt.AddDays(-1),
                ExpiresAt = dueAt.AddDays(3),
                OperatorRequestedAt = operatorReview ? dueAt.AddHours(-2) : null,
            });
            db.StayGuests.Add(new StayGuest
            {
                BookingId = booking.Id,
                OrgId = world.OrgId,
                GuestId = guest.Id,
                Type = StayGuestType.SingleGuest,
                FirstName = guest.FirstName,
                LastName = guest.LastName,
                Gender = Gender.Female,
                DateOfBirth = dueAt.Date.AddYears(-30),
                BornInItaly = true,
                BirthComuneName = "Milano",
                BirthProvince = "MI",
                CitizenshipName = "Italia",
                DocumentType = GuestDocumentType.IdentityCard,
                DocumentNumber = "CA12345AB",
                DocumentIssuePlaceName = "Milano",
            });
            return booking;
        }

        var pending = SeedArrival(property.Id);
        var operatorReview = SeedArrival(property.Id, operatorReview: true);
        var hidden = SeedArrival(world.Hidden.Id);
        if (early)
        {
            foreach (var status in new[] { GuestHostExtraStatus.Paid, GuestHostExtraStatus.Requested,
                GuestHostExtraStatus.CapturePending, GuestHostExtraStatus.Cancelled, GuestHostExtraStatus.Declined })
            {
                db.GuestHostExtraOrders.Add(new GuestHostExtraOrder
                {
                    OrgId = world.OrgId,
                    BookingId = pending.Id,
                    ExtraId = Guid.NewGuid(),
                    Name = "Early",
                    CreatedAt = dueAt.AddDays(-1),
                    Status = status,
                    AgreedCalendar = GuestHostExtraCalendar.EarlyCheckIn,
                    AgreedTime = status == GuestHostExtraStatus.Paid ? new TimeOnly(13, 30) : new TimeOnly(10, 0)
                });
            }
        }
        await db.SaveChangesAsync();

        var guests = new StayGuestService(db, new AlloggiatiCodeTableService(db, NullLogger<AlloggiatiCodeTableService>.Instance));
        var activities = new InternalActivityService(db, NullLogger<InternalActivityService>.Instance, clock, guests);
        var reconcile = new ArrivalIdentityTodoReconciler(db, activities, flags, clock);
        var dashboard = HostTodayServiceTests.NewService(db, clock, flags);
        var scope = world.Restricted;
        var ct = CancellationToken.None;
        var codes = new AccessCodeService(db, NullLogger<AccessCodeService>.Instance, flags: flags, clock: clock);
        var emails = new Mock<IEmailQueue>();
        emails.Setup(e => e.Enqueue(It.IsAny<string>(), It.IsAny<EmailContent>(), EmailTemplates.Names.GuestAccessCode)).Returns(true);
        var chat = new Mock<IMessageReplyService>();
        var thread = new MessageThreadKey(MessageThreadSource.Direct, pending.Id);
        chat.Setup(m => m.ChooseChannelAsync(It.IsAny<HostScope>(), pending.Id, ct))
            .ReturnsAsync(new MessageContactOptions(MessageContactChannel.Direct, thread, null, false, false));
        chat.Setup(m => m.ChooseChannelAsync(It.IsAny<HostScope>(), operatorReview.Id, ct))
            .ReturnsAsync(new MessageContactOptions(MessageContactChannel.None, null, null, false, false));
        chat.Setup(m => m.ReplyAsync(It.IsAny<HostScope>(), thread, It.IsAny<string>(), It.IsAny<string>(), null,
            MessageOrigin.Automation, null, ct))
            .ReturnsAsync(new MessageReplyResult(MessageContactChannel.Direct, thread, null, OtaMessageDeliveryState.Sent, false, null));
        var languages = new Mock<IGuestEmailLanguageProvider>();
        languages.Setup(l => l.ForBookingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<System.Globalization.CultureInfo>(),
            It.IsAny<string?>(), ct)).ReturnsAsync(EmailTemplates.DefaultCulture);
        using var attempts = new MemoryCache(new MemoryCacheOptions());
        var delivery = new ArrivalAccessDelivery(db, flags, codes, emails.Object, chat.Object, languages.Object,
            attempts, clock, NullLogger<ArrivalAccessDelivery>.Instance);

        await delivery.RunAsync(ct);
        emails.VerifyNoOtherCalls();
        Assert.Null(await codes.GetArrivalCodeAsync(world.OrgId, pending.Id, ct));
        await reconcile.ReconcileAsync(scope, ct);
        Assert.Empty(await db.InternalActivities.ToListAsync(ct));

        clock.SetUtcNow(dueAt);
        var disabled = new AccessCodeService(db, NullLogger<AccessCodeService>.Instance, flags: new TestFeatureFlags(), clock: clock);
        Assert.Null(await disabled.GetArrivalCodeAsync(world.OrgId, pending.Id, ct));
        if (early)
        {
            Assert.Null(await codes.GetArrivalCodeAsync(world.OrgId, operatorReview.Id, ct));
            pending.NoShowAt = dueAt;
            await db.SaveChangesAsync(ct);
            Assert.Null(await codes.GetArrivalCodeAsync(world.OrgId, pending.Id, ct));
            pending.NoShowAt = null;
            await db.SaveChangesAsync(ct);
        }
        await delivery.RunAsync(ct);
        await delivery.RunAsync(ct);
        Assert.Equal("8426", await codes.GetArrivalCodeAsync(world.OrgId, pending.Id, ct));
        Assert.Equal("8426", await codes.GetAccessCodeAsync(pending.Id, world.OwnerUserId, scope, ct));
        Assert.Null(await codes.GetAccessCodeAsync(hidden.Id, world.OwnerUserId, scope, ct));
        Assert.Null(await codes.GetArrivalCodeAsync(world.OtherOrgId, pending.Id, ct));
        Assert.Null(await codes.GetReleasableCodeAsync(pending.Id, AccessCodeReleaseChannels.Screen, ct));
        Assert.Empty(await db.BiometricVerificationLogs.Where(log => log.BookingId == pending.Id).ToListAsync(ct));
        var sent = await db.AccessCodeReleaseLogs.Where(log => log.BookingId == pending.Id).Select(log => log.Channel).ToListAsync(ct);
        Assert.Equal(new[] { AccessCodeReleaseChannels.ArrivalChat, AccessCodeReleaseChannels.ArrivalEmail }, sent.Order(StringComparer.Ordinal));
        chat.Verify(m => m.ReplyAsync(It.IsAny<HostScope>(), thread, It.Is<string>(text => text.Contains("8426")),
            It.Is<string>(key => GuestMessageRules.NormalizeIdempotencyKey(key) == key), null, MessageOrigin.Automation, null, ct), Times.Once);
        await reconcile.ReconcileAsync(scope, ct);
        await reconcile.ReconcileAsync(scope, ct);
        var task = Assert.Single(await activities.GetPendingAsync(scope, ct), item => item.ActivityType == nameof(ActivityType.CheckInArrivalFollowUp));
        Assert.Equal(pending.Id, task.EntityId);
        Assert.Equal(ActivityAction.CopyCheckInLink, task.Action);
        Assert.Equal(ActivityUrgency.High, task.Urgency);
        Assert.Equal(dueAt, task.Deadline);
        Assert.DoesNotContain(await db.InternalActivities.ToListAsync(ct), item => item.EntityId == operatorReview.Id || item.EntityId == hidden.Id);

        var today = await dashboard.GetTodayAsync(scope, new HostTodayOptions(), ct);
        var followUp = Assert.Single(today.Todo.Items, item => item.BookingId == pending.Id && item.Action == HostTodoAction.CompleteGuestCheckIn);
        Assert.Equal(HostTodoAction.CompleteGuestCheckIn, followUp.Action);
        Assert.Equal(dueAt, followUp.DueAt);
        Assert.Contains(followUp.Missing, missing => missing.Code == ComplianceMissingCodes.GuestIdentityPendingAtArrival);

        db.BiometricVerificationLogs.Add(new BiometricVerificationLog
        {
            OrgId = world.OrgId,
            BookingId = pending.Id,
            GuestId = pending.GuestId,
            Method = VerificationMethod.Operator,
            Outcome = BiometricOutcome.Accept,
            CreatedAt = dueAt.AddMinutes(1),
        });
        await db.SaveChangesAsync(ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await reconcile.ReconcileAsync(scope, ct);
        Assert.Contains(await activities.GetPendingAsync(scope, ct), item => item.Id == task.Id);

        var session = await db.GuestCheckInSessions.SingleAsync(s => s.BookingId == pending.Id, ct);
        session.Status = GuestCheckInSessionStatus.Completo;
        await db.SaveChangesAsync(ct);
        await reconcile.ReconcileAsync(scope, ct);
        Assert.Equal(InternalActivity.ClosedBySystem, (await db.InternalActivities.SingleAsync(item => item.Id == task.Id, ct)).ClosedBy);
        Assert.DoesNotContain((await dashboard.GetTodayAsync(scope, new HostTodayOptions(), ct)).Todo.Items,
            item => item.BookingId == pending.Id && item.Action == HostTodoAction.CompleteGuestCheckIn);
    }
}
