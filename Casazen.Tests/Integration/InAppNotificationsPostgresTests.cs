using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Push;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Xunit;

namespace Casazen.Tests.Integration;

/// <summary>
/// UI-12a on a real PostgreSQL database: what the in-memory tests cannot prove about the in-app notifications. The table, its
/// unique and composite indexes and its two cascading keys; the job that writes the rows losing a race on the unique index
/// without an error and without a second row; the single statements that mark as read and delete (<c>ExecuteUpdate</c>,
/// <c>ExecuteDelete</c>); whose rows a user reaches (its own, in its orgs, with or without the host-org tenant filter);
/// and what happens to the rows when the user or the org is deleted (erasure).
/// </summary>
public class InAppNotificationsPostgresTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));
    private PostgresTestDatabase? _database;
    private OrgInvitationTestKit _kit = null!;

    public async Task InitializeAsync()
    {
        _database = await PostgresTestDatabase.CreateMigratedAsync();

        _kit = new OrgInvitationTestKit(() => _database.CreateContext());
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private AppDbContext NewDb() => _database!.CreateContext();

    private InAppNotificationService Service(AppDbContext db) =>
        new(db, _clock, NullLogger<InAppNotificationService>.Instance);

    private InAppNotificationJob Job(AppDbContext db) =>
        new(db, _clock, new NoOpInAppNotificationPublisher(), NullLogger<InAppNotificationJob>.Instance);

    private async Task RunJobAsync(string deliveryKey, QueuedInAppNotification queued)
    {
        await using var db = NewDb();
        await Job(db).CreateAsync(deliveryKey, queued, CancellationToken.None);
    }

    private async Task<T> CallAsync<T>(Func<InAppNotificationService, Task<T>> call)
    {
        await using var db = NewDb();
        return await call(Service(db));
    }

    private async Task<string> TextAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private async Task<int> ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync();
    }

    private async Task<(Guid OrgId, string UserId)> SeedHostAsync(string ownerId)
    {
        var (org, owner) = await _kit.SeedOwnerOrgAsync(ownerId);
        return (org.Id, owner.Id);
    }

    private async Task<Guid> SeedSupplierOrgAsync(params (string UserId, bool Active, bool OrgIdIsTheSupplierOrg)[] users)
    {
        await using var db = NewDb();
        var org = OrgTeamTestData.AddOrg(db, OrgType.Supplier);
        foreach (var (userId, active, orgIdIsTheSupplierOrg) in users)
        {
            var user = OrgTeamTestData.AddUser(db, userId, orgIdIsTheSupplierOrg ? org.Id : null, UserRole.Supplier);
            user.SupplierOrgId = org.Id;
            user.IsActive = active;
        }

        await db.SaveChangesAsync();
        return org.Id;
    }

    private async Task<Guid> SeedPropertyAsync(Guid orgId, string ownerId)
    {
        await using var db = NewDb();
        var property = new Property
        {
            OwnerId = ownerId,
            OrgId = orgId,
            Name = "Casa UI12a",
            Address = $"Via UI12a {Guid.NewGuid():N}",
            City = "Roma",
            PostalCode = "00100",
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100m,
            CinCode = "IT058091C27G5FFZDZ",
            IsActive = true,
        };
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property.Id;
    }

    private static InAppNotification Row(string userId, Guid orgId, DateTime createdAt, DateTime? readAt = null, string? key = null) => new()
    {
        UserId = userId,
        OrgId = orgId,
        Type = PushTypes.NewBooking,
        EntityId = Guid.NewGuid(),
        DeliveryKey = key ?? $"key:{Guid.NewGuid():N}",
        CreatedAt = createdAt,
        ReadAt = readAt,
    };

    private async Task AddAsync(params InAppNotification[] rows)
    {
        await using var db = NewDb();
        db.InAppNotifications.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private async Task<List<InAppNotification>> RowsAsync(string? userId = null)
    {
        await using var db = NewDb();
        return await db.InAppNotifications.AsNoTracking()
            .Where(n => userId == null || n.UserId == userId)
            .OrderBy(n => n.CreatedAt).ThenBy(n => n.UserId)
            .ToListAsync();
    }

    [PostgresFact]
    public async Task CheckInCleanup_PreExistingObsoleteItems_ArchivesAndKeepsActionableItems()
    {
        var (orgId, owner) = await SeedHostAsync("auth0|cleanup");
        var propertyId = await SeedPropertyAsync(orgId, owner);
        var guest = new Guest { OrgId = orgId, FirstName = "Ospite", LastName = "Test" };
        Booking Stay() => new()
        {
            OrgId = orgId,
            PropertyId = propertyId,
            GuestId = guest.Id,
            CheckInDate = Now.Date,
            CheckOutDate = Now.Date.AddDays(2),
            NumberOfGuests = 1,
            Status = BookingStatus.Confirmed,
        };

        var complete = Stay();
        var invalid = Stay();
        var missing = Stay();
        var noShow = Stay();
        noShow.NoShowAt = Now.AddMinutes(-30);
        var readAt = Now.AddMinutes(-15);
        InAppNotification Alert(Booking booking, string type, DateTime? alreadyRead = null)
        {
            var row = Row(owner, orgId, Now.AddHours(-1), alreadyRead);
            row.Type = type;
            row.EntityId = booking.Id;
            return row;
        }

        var stale = new[]
        {
            Alert(complete, PushTypes.GuestDataMissing, readAt),
            Alert(invalid, PushTypes.GuestDataMissing),
            Alert(noShow, PushTypes.GuestDataMissing),
            Alert(complete, PushTypes.VerificationRequired),
        };
        var active = new[]
        {
            Alert(missing, PushTypes.GuestDataMissing),
            Alert(missing, PushTypes.VerificationRequired),
            Alert(complete, PushTypes.NewBooking),
        };
        var newAlert = Alert(complete, PushTypes.GuestDataMissing);
        newAlert.CreatedAt = Now.AddMinutes(1);
        var popup = new PopupAlert
        {
            OrgId = orgId,
            UserId = owner,
            EntityType = PopupAlert.BookingEntityType,
            EntityId = invalid.Id,
            AlertType = AlertType.CheckInPending,
            CreatedAt = Now.AddHours(-1),
            RemindAt = Now.AddDays(1),
        };
        InternalActivity Todo(Booking booking, ActivityAction action) => new()
        {
            OrgId = orgId,
            EntityId = booking.Id,
            EntityType = InternalActivity.BookingEntityType,
            ActivityType = action == ActivityAction.StartCheckIn ? nameof(ActivityType.CheckInPending) : nameof(ActivityType.IdentityVerification),
            Action = action,
            Reason = action == ActivityAction.StartCheckIn ? ComplianceReasonCodes.GuestDataMissing : null,
            CreatedAt = Now.AddHours(-1),
            ScheduledAt = Now,
        };

        var staleTask = Todo(complete, ActivityAction.StartCheckIn);
        var pendingTask = Todo(missing, ActivityAction.VerifyIdentity);
        var fixtureGuests = new Dictionary<Guid, IReadOnlyList<StayGuest>>
        {
            [complete.Id] = [Document("AB123456")],
            [invalid.Id] = [Document("****456")],
            [missing.Id] = [],
        };
        await using (var db = NewDb())
        {
            db.Guests.Add(guest);
            db.Bookings.AddRange(complete, invalid, missing, noShow);
            db.GuestCheckInSessions.Add(new GuestCheckInSession
            {
                OrgId = orgId,
                BookingId = missing.Id,
                OperatorRequestedAt = Now.AddHours(-2),
                ExpiresAt = Now.AddDays(1),
                TokenHash = new string('a', 64),
            });
            db.InAppNotifications.AddRange(stale.Concat(active).Append(newAlert));
            db.PopupAlerts.Add(popup);
            db.InternalActivities.AddRange(staleTask, pendingTask);
            await db.SaveChangesAsync();
        }

        var stayGuests = new Mock<IStayGuestService>();
        stayGuests.Setup(s => s.GetForBookingsAsync(It.IsAny<IReadOnlyCollection<Booking>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(fixtureGuests);
        var publisher = new Mock<IInAppNotificationPublisher>();
        await using (var db = NewDb())
        {
            var cleanup = new CheckInNoticeCleanup(db, stayGuests.Object, publisher.Object, NullLogger<CheckInNoticeCleanup>.Instance);
            await cleanup.RunAsync(Now, CancellationToken.None);
            await cleanup.RunAsync(Now, CancellationToken.None);

            Assert.Equal(Now, (await db.PopupAlerts.SingleAsync(a => a.Id == popup.Id)).DismissedAt);
            var closed = await db.InternalActivities.SingleAsync(a => a.Id == staleTask.Id);
            Assert.Equal((Now, InternalActivity.StatusCompleted, InternalActivity.ClosedBySystem),
                (closed.CompletedAt, closed.Status, closed.ClosedBy));
            Assert.Null((await db.InternalActivities.SingleAsync(a => a.Id == pendingTask.Id)).CompletedAt);
        }

        var stored = (await RowsAsync(owner)).ToDictionary(n => n.Id);
        Assert.All(stale, n => Assert.Equal(Now, stored[n.Id].ArchivedAt));
        Assert.Equal(readAt, stored[stale[0].Id].ReadAt);
        Assert.Equal(Now, stored[stale[1].Id].ReadAt);
        var page = await CallAsync(s => s.ListAsync(owner, false, 1, 20));
        Assert.Equal(active.Append(newAlert).Select(n => n.Id).Order(), page.Items.Select(n => n.Id).Order());
        Assert.Equal(4, await CallAsync(s => s.CountUnreadAsync(owner)));
        publisher.Verify(p => p.PublishAsync(owner, null, null, It.IsAny<CancellationToken>()), Times.Once);

        static StayGuest Document(string number) => new()
        {
            Type = StayGuestType.SingleGuest,
            FirstName = "Ospite",
            LastName = "Test",
            Gender = Gender.Female,
            DateOfBirth = Now.AddYears(-30),
            BornInItaly = true,
            BirthComuneName = "Roma",
            BirthProvince = "RM",
            CitizenshipName = "Italia",
            DocumentType = GuestDocumentType.Passport,
            DocumentNumber = number,
            DocumentIssuePlaceName = "Roma",
        };
    }

    private static QueuedInAppNotification Queued(PushAudienceKind kind, Guid audienceId, string type, Guid? entityId = null) => new()
    {
        AudienceKind = kind,
        AudienceId = audienceId,
        Type = type,
        EntityId = entityId,
        OccurredAt = Now,
    };

    [PostgresFact]
    public async Task Table_HasItsIndexesItsTimestampColumnsAndTheTwoCascadingKeys()
    {
        var unique = await TextAsync("SELECT indexdef FROM pg_indexes WHERE indexname = 'UIX_InAppNotifications_DeliveryKey_UserId'");
        Assert.Contains("UNIQUE", unique);
        Assert.Contains("(\"DeliveryKey\", \"UserId\")", unique);
        Assert.Contains(
            "(\"UserId\", \"ReadAt\", \"CreatedAt\")",
            await TextAsync("SELECT indexdef FROM pg_indexes WHERE indexname = 'IX_InAppNotifications_UserId_ReadAt_CreatedAt'"));
        Assert.Equal("1", await TextAsync("SELECT COUNT(*) FROM pg_indexes WHERE indexname = 'IX_InAppNotifications_CreatedAt'"));
        Assert.Equal("1", await TextAsync("SELECT COUNT(*) FROM pg_indexes WHERE indexname = 'IX_InAppNotifications_OrgId'"));
        foreach (var column in new[] { "CreatedAt", "ReadAt" })
        {
            Assert.Equal(
                "timestamp with time zone",
                await TextAsync($"SELECT data_type FROM information_schema.columns WHERE table_name = 'InAppNotifications' AND column_name = '{column}'"));
        }

        Assert.Equal("YES", await TextAsync("SELECT is_nullable FROM information_schema.columns WHERE table_name = 'InAppNotifications' AND column_name = 'ReadAt'"));
        Assert.Equal("YES", await TextAsync("SELECT is_nullable FROM information_schema.columns WHERE table_name = 'InAppNotifications' AND column_name = 'EntityId'"));
        Assert.Equal("c", await TextAsync("SELECT confdeltype FROM pg_constraint WHERE conname = 'FK_InAppNotifications_Orgs_OrgId'"));
        Assert.Equal("c", await TextAsync("SELECT confdeltype FROM pg_constraint WHERE conname = 'FK_InAppNotifications_Users_UserId'"));
    }

    [PostgresFact]
    public async Task UniqueIndex_TheSameKeyAndUserTwice_IsRefused_AnotherUserOrAnotherKeyIsNot()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");
        var (_, bruno) = await SeedHostAsync("auth0|bruno");
        await AddAsync(Row(anna, orgId, Now, key: "booking:x:new"));

        await using (var duplicate = NewDb())
        {
            duplicate.InAppNotifications.Add(Row(anna, orgId, Now, key: "booking:x:new"));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
            var pg = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, pg.SqlState);
            Assert.Equal(InAppNotification.OncePerEventAndUserIndexName, pg.ConstraintName);
        }

        await AddAsync(Row(bruno, orgId, Now, key: "booking:x:new"), Row(anna, orgId, Now, key: "booking:x:other"));
        Assert.Equal(3, (await RowsAsync()).Count);
    }

    [PostgresFact]
    public async Task ForeignKeys_ARowOfAnUnknownUserOrOrg_IsRefused()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");

        await using (var db = NewDb())
        {
            db.InAppNotifications.Add(Row("auth0|nobody", orgId, Now));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }

        await using (var db = NewDb())
        {
            db.InAppNotifications.Add(Row(anna, Guid.NewGuid(), Now));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }
    }

    [PostgresFact]
    public async Task Job_TheInstantOfTheEvent_IsStoredAndReadBackExactly_ToTheMicrosecond()
    {
        var supplierOrgId = await SeedSupplierOrgAsync(("auth0|sara", true, true));
        var queued = Queued(PushAudienceKind.SupplierOrg, supplierOrgId, PushTypes.ServiceRequestCreated, Guid.NewGuid());
        queued.OccurredAt = Now.AddTicks(7);

        await RunJobAsync("service-request:t:created", queued);

        var row = Assert.Single(await RowsAsync("auth0|sara"));
        Assert.Equal(Now, row.CreatedAt);
        Assert.Equal(supplierOrgId, row.OrgId);
        Assert.Equal(queued.EntityId, row.EntityId);
    }

    [PostgresFact]
    public async Task Job_PropertyHosts_TellsTheOwnerOfTheOrg_WithNoDeviceAndOnce()
    {
        var (orgId, owner) = await SeedHostAsync("auth0|anna");
        var propertyId = await SeedPropertyAsync(orgId, owner);
        var queued = Queued(PushAudienceKind.PropertyHosts, propertyId, PushTypes.ServiceRequestCompleted, Guid.NewGuid());

        await RunJobAsync("service-request:r:Completato", queued);
        await RunJobAsync("service-request:r:Completato", queued);

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((owner, orgId, PushTypes.ServiceRequestCompleted, queued.EntityId), (row.UserId, row.OrgId, row.Type, row.EntityId));
    }

    [PostgresFact]
    public async Task Job_SupplierOrg_TellsTheActiveUsersLinkedToTheSupplier_UnderTheSupplierOrg()
    {
        var (hostOrgId, hostAndSupplier) = await SeedHostAsync("auth0|host-and-supplier");
        var supplierOrgId = await SeedSupplierOrgAsync(("auth0|sara", true, true), ("auth0|gone", false, true));
        await using (var db = NewDb())
        {
            (await db.Users.SingleAsync(u => u.Id == hostAndSupplier)).SupplierOrgId = supplierOrgId;
            await db.SaveChangesAsync();
        }

        await RunJobAsync("service-request:s:created", Queued(PushAudienceKind.SupplierOrg, supplierOrgId, PushTypes.ServiceRequestCreated));

        var rows = await RowsAsync();
        Assert.Equal(["auth0|host-and-supplier", "auth0|sara"], rows.Select(r => r.UserId).Order(StringComparer.Ordinal));
        Assert.All(rows, row => Assert.Equal(supplierOrgId, row.OrgId));
        Assert.DoesNotContain(rows, row => row.OrgId == hostOrgId);
    }

    [PostgresFact]
    public async Task Job_SeveralRunsOfTheSameEventAtTheSameTime_LoseTheRaceOnTheIndexQuietly_AndLeaveOneRowPerUser()
    {
        var supplierOrgId = await SeedSupplierOrgAsync(
            ("auth0|u1", true, true), ("auth0|u2", true, true), ("auth0|u3", true, true), ("auth0|u4", true, true));
        var queued = Queued(PushAudienceKind.SupplierOrg, supplierOrgId, PushTypes.ServiceRequestCreated, Guid.NewGuid());

        const int runs = 4;
        var rendezvous = new InsertRendezvous(runs);
        var options = new DbContextOptionsBuilder<AppDbContext>(_database!.CreateOptions()).AddInterceptors(rendezvous).Options;
        var tasks = Enumerable.Range(0, runs).Select(_ => Task.Run(async () =>
        {
            await using var db = new AppDbContext(options);
            await Job(db).CreateAsync("service-request:race:created", queued, CancellationToken.None);
        })).ToList();

        await Task.WhenAll(tasks);

        Assert.True(rendezvous.Arrived >= runs);
        var rows = await RowsAsync();
        Assert.Equal(["auth0|u1", "auth0|u2", "auth0|u3", "auth0|u4"], rows.Select(r => r.UserId).Order(StringComparer.Ordinal));
        Assert.All(rows, row => Assert.Equal("service-request:race:created", row.DeliveryKey));
    }

    [PostgresFact]
    public async Task Job_ARunThatMeetsARowWrittenMeanwhile_WritesOnlyWhatIsMissing()
    {
        var supplierOrgId = await SeedSupplierOrgAsync(("auth0|u1", true, true), ("auth0|u2", true, true));
        await AddAsync(Row("auth0|u1", supplierOrgId, Now.AddMinutes(-1), key: "service-request:k:created"));

        await RunJobAsync("service-request:k:created", Queued(PushAudienceKind.SupplierOrg, supplierOrgId, PushTypes.ServiceRequestCreated));

        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(Now.AddMinutes(-1), rows.Single(r => r.UserId == "auth0|u1").CreatedAt);
        Assert.Equal(Now, rows.Single(r => r.UserId == "auth0|u2").CreatedAt);
    }

    [PostgresFact]
    public async Task MarkRead_SetsTheInstantOnceAndOnlyOnTheCallersOwnRow()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");
        var (otherOrgId, bruno) = await SeedHostAsync("auth0|bruno");
        var mine = Row(anna, orgId, Now.AddMinutes(-5));
        var mineToo = Row(anna, orgId, Now.AddMinutes(-4));
        var his = Row(bruno, otherOrgId, Now.AddMinutes(-3));
        await AddAsync(mine, mineToo, his);

        _clock.SetUtcNow(new DateTimeOffset(Now.AddTicks(7)));
        await CallAsync(async s => { await s.MarkReadAsync(anna, mine.Id); return 0; });
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await CallAsync(async s => { await s.MarkReadAsync(anna, mine.Id); return 0; }); // idempotent: still the first instant

        var rows = (await RowsAsync()).ToDictionary(r => r.Id);
        Assert.Equal(Now, rows[mine.Id].ReadAt);
        Assert.Null(rows[mineToo.Id].ReadAt);
        Assert.Null(rows[his.Id].ReadAt);
    }

    [PostgresFact]
    public async Task MarkRead_AnotherUsersRowARowOfAnOrgTheUserDoesNotBelongToOrAnIdThatDoesNotExist_IsNotFound_AndNothingChanges()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");
        var (otherOrgId, bruno) = await SeedHostAsync("auth0|bruno");
        var his = Row(bruno, otherOrgId, Now.AddMinutes(-3));
        var mineInAnotherOrg = Row(anna, otherOrgId, Now.AddMinutes(-2));
        var mine = Row(anna, orgId, Now.AddMinutes(-1));
        await AddAsync(his, mineInAnotherOrg, mine);

        foreach (var id in new[] { his.Id, mineInAnotherOrg.Id, Guid.NewGuid() })
            await Assert.ThrowsAsync<NotFoundException>(() => CallAsync(async s => { await s.MarkReadAsync(anna, id); return 0; }));

        Assert.All(await RowsAsync(), row => Assert.Null(row.ReadAt));
    }

    [PostgresFact]
    public async Task MarkAllRead_MarksTheCallersUnreadRowsOnly_ReturnsHowManyAndKeepsTheInstantOfTheReadOnes()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");
        var (otherOrgId, bruno) = await SeedHostAsync("auth0|bruno");
        var readEarlier = Row(anna, orgId, Now.AddMinutes(-9), readAt: Now.AddMinutes(-8));
        await AddAsync(
            Row(anna, orgId, Now.AddMinutes(-7)),
            Row(anna, orgId, Now.AddMinutes(-6)),
            readEarlier,
            Row(anna, otherOrgId, Now.AddMinutes(-5)),
            Row(bruno, otherOrgId, Now.AddMinutes(-4)));

        var marked = await CallAsync(s => s.MarkAllReadAsync(anna));
        var again = await CallAsync(s => s.MarkAllReadAsync(anna));

        Assert.Equal(2, marked);
        Assert.Equal(0, again);
        var rows = await RowsAsync();
        Assert.Equal(Now, rows.Single(r => r.CreatedAt == Now.AddMinutes(-7)).ReadAt);
        Assert.Equal(Now, rows.Single(r => r.CreatedAt == Now.AddMinutes(-6)).ReadAt);
        Assert.Equal(Now.AddMinutes(-8), rows.Single(r => r.Id == readEarlier.Id).ReadAt);
        Assert.Null(rows.Single(r => r.UserId == anna && r.OrgId == otherOrgId).ReadAt);
        Assert.Null(rows.Single(r => r.UserId == bruno).ReadAt);
        Assert.Equal(0, await CallAsync(s => s.CountUnreadAsync(anna)));
    }

    [PostgresFact]
    public async Task PurgeExpired_DeletesWhatIsOlderThanNinetyDays_ReadOrNot_OfAnyUserAndOrg()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");
        var (otherOrgId, bruno) = await SeedHostAsync("auth0|bruno");
        var cutoff = Now.AddDays(-InAppNotificationLimits.RetentionDays);
        var expiredUnread = Row(anna, orgId, cutoff.AddSeconds(-1));
        var expiredRead = Row(bruno, otherOrgId, cutoff.AddDays(-30), readAt: cutoff.AddDays(-29));
        var exactlyAtTheLimit = Row(anna, orgId, cutoff);
        var recent = Row(bruno, otherOrgId, Now.AddDays(-89));
        var today = Row(anna, orgId, Now);
        await AddAsync(expiredUnread, expiredRead, exactlyAtTheLimit, recent, today);

        var deleted = await CallAsync(s => s.PurgeExpiredAsync());
        var deletedAgain = await CallAsync(s => s.PurgeExpiredAsync());

        Assert.Equal(2, deleted);
        Assert.Equal(0, deletedAgain);
        Assert.Equivalent(
            new[] { exactlyAtTheLimit.Id, recent.Id, today.Id },
            (await RowsAsync()).Select(r => r.Id));
    }

    [PostgresFact]
    public async Task List_AHostUserOnARequestContext_ReadsItsOwnRowsOfItsOrgAndNoOneElses()
    {
        var (orgA, anna) = await SeedHostAsync("auth0|anna");
        var (orgB, bruno) = await SeedHostAsync("auth0|bruno");
        var mine = Row(anna, orgA, Now.AddMinutes(-2));
        await AddAsync(mine, Row(bruno, orgB, Now.AddMinutes(-1)), Row(anna, orgB, Now.AddMinutes(-3)));

        await using var asAnna = new AppDbContext(_database!.CreateOptions(), new FixedTenantContext(orgA, filterEnabled: true));
        var page = await Service(asAnna).ListAsync(anna, false, 1, 20);

        Assert.Equal([mine.Id], page.Items.Select(i => i.Id));
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(1, await Service(asAnna).CountUnreadAsync(anna));
        Assert.Equal(
            [mine.Id],
            await asAnna.InAppNotifications.AsNoTracking().Where(n => n.UserId == anna).Select(n => n.Id).ToListAsync());
        Assert.Empty(await asAnna.InAppNotifications.AsNoTracking().Where(n => n.UserId == bruno).ToListAsync());
    }

    [PostgresFact]
    public async Task List_ASupplierOnlyAccount_ReadsItsRowsEvenThoughTheTenantFilterMatchesNothing()
    {
        var supplierOrgId = await SeedSupplierOrgAsync(("auth0|sara", true, false));
        var row = Row("auth0|sara", supplierOrgId, Now.AddMinutes(-1));
        await AddAsync(row);

        await using var asSara = new AppDbContext(_database!.CreateOptions(), new FixedTenantContext(null, filterEnabled: true));
        Assert.Empty(await asSara.InAppNotifications.ToListAsync());

        var page = await Service(asSara).ListAsync("auth0|sara", false, 1, 20);
        await Service(asSara).MarkReadAsync("auth0|sara", row.Id);

        Assert.Equal([row.Id], page.Items.Select(i => i.Id));
        Assert.Equal(0, await Service(asSara).CountUnreadAsync("auth0|sara"));
    }

    [PostgresFact]
    public async Task DeletingTheUser_TakesItsNotificationsWithIt_NoOneElses()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");
        var (otherOrgId, bruno) = await SeedHostAsync("auth0|bruno");
        await AddAsync(Row(anna, orgId, Now), Row(anna, orgId, Now.AddMinutes(-1)), Row(bruno, otherOrgId, Now));

        Assert.Equal(1, await ExecuteAsync($"DELETE FROM \"Users\" WHERE \"Id\" = '{anna}'"));

        Assert.Empty(await RowsAsync(anna));
        Assert.Single(await RowsAsync(bruno));
    }

    [PostgresFact]
    public async Task DeletingTheOrg_TakesItsNotificationsWithIt_TheOnesOfOtherOrgsStay()
    {
        var (orgId, anna) = await SeedHostAsync("auth0|anna");
        Guid emptyOrg;
        await using (var db = NewDb())
        {
            emptyOrg = OrgTeamTestData.AddOrg(db, OrgType.Supplier).Id;
            await db.SaveChangesAsync();
        }

        await AddAsync(Row(anna, emptyOrg, Now), Row(anna, emptyOrg, Now.AddMinutes(-1)), Row(anna, orgId, Now));

        Assert.Equal(1, await ExecuteAsync($"DELETE FROM \"Orgs\" WHERE \"Id\" = '{emptyOrg}'"));

        var left = await RowsAsync(anna);
        Assert.Equal(orgId, Assert.Single(left).OrgId);
    }

    /// <summary>
    /// Holds the first save that adds an in-app notification of every run until <c>parties</c> saves have arrived, so that all
    /// the runs of the job read the same empty state before any of them writes. One instance for all the contexts of the test.
    /// </summary>
    private sealed class InsertRendezvous(int parties) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public int Arrived => Volatile.Read(ref _arrived);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var addsNotifications = eventData.Context?.ChangeTracker.Entries<InAppNotification>()
                .Any(entry => entry.State == EntityState.Added) == true;
            if (!addsNotifications)
                return result;

            // Only the first save of each run waits: the saves after a lost race (the rows still missing) go straight on.
            var arrival = Interlocked.Increment(ref _arrived);
            if (arrival <= parties)
            {
                if (arrival == parties)
                    _allArrived.TrySetResult();

                await _allArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }

    private sealed class FixedTenantContext(Guid? orgId, bool filterEnabled) : ITenantContext
    {
        public Guid? OrgId { get; } = orgId;

        public bool FilterEnabled { get; } = filterEnabled;
    }
}
