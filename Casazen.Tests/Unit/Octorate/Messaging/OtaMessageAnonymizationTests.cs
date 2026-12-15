using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

/// <summary>
/// The copy of the OTA conversations leaves with the guest (E05/F01/US01/T03, ADR-032-R13, docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura): the erasure or the anonymization
/// of a guest empties the words and the names of the threads of its bookings, a later read of the channel manager brings none of it back, and the
/// retention anonymizes the copy when the data of its stay expires, and only then.
/// </summary>
public class OtaMessageAnonymizationTests
{
    private static readonly DateTime Now = new(2026, 11, 6, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GuestErasure_AnonymizesOtaMessages_Test()
    {
        await using var db = NewDb($"ota-erasure-{Guid.NewGuid():N}");
        var orgId = Guid.NewGuid();
        var erased = new Guest { OrgId = orgId, FirstName = "Giulietta", LastName = "Verdi", Email = "giulietta@example.com" };
        var other = new Guest { OrgId = orgId, FirstName = "Anna", LastName = "Neri", Email = "anna@example.com" };
        var propertyId = Guid.NewGuid();
        var erasedBooking = NewBooking(orgId, propertyId, erased.Id, "R-1");
        var otherBooking = NewBooking(orgId, propertyId, other.Id, "R-2");
        var mine = NewThread(orgId, erasedBooking.Id, "1", "Giulietta Verdi");
        var theirs = NewThread(orgId, otherBooking.Id, "2", "Anna Neri");
        var inquiry = NewThread(orgId, null, "3", "Un Altro Ospite");
        db.Guests.AddRange(erased, other);
        db.Bookings.AddRange(erasedBooking, otherBooking);
        db.OtaMessageThreads.AddRange(mine, theirs, inquiry);
        db.OtaMessages.AddRange(
            NewMessage(mine, "10", OtaMessageDirection.Inbound, "Giulietta Verdi", "Il mio telefono e 333 1234567", "https://resx.example.test/doc-1.jpg"),
            NewMessage(mine, "11", OtaMessageDirection.Outbound, "Casa del Lago", "Grazie, ci vediamo sabato", null),
            NewMessage(theirs, "20", OtaMessageDirection.Inbound, "Anna Neri", "Siamo in due", null),
            NewMessage(inquiry, "30", OtaMessageDirection.Inbound, "Un Altro Ospite", "Avete posto a Pasqua?", null));
        await db.SaveChangesAsync();
        var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);

        var outcome = await eraser.AnonymizeAsync(erased, Now, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.True(outcome.Changed);
        db.ChangeTracker.Clear();
        var erasedThread = await db.OtaMessageThreads.SingleAsync(t => t.Id == mine.Id);
        Assert.Equal(GuestDataEraser.AnonymizedName, erasedThread.GuestDisplayName);
        Assert.Equal(Now, erasedThread.AnonymizedAt);
        var erasedMessages = await db.OtaMessages.Where(m => m.ThreadId == mine.Id).OrderBy(m => m.OctorateMessageId).ToListAsync();
        Assert.Equal(2, erasedMessages.Count);
        Assert.All(erasedMessages, message =>
        {
            Assert.Equal(string.Empty, message.Text);
            Assert.Equal(GuestDataEraser.AnonymizedName, message.SenderName);
            Assert.Null(message.AttachmentUrl);
            Assert.Null(message.AttachmentContentType);
        });

        Assert.Equal(["10", "11"], erasedMessages.Select(m => m.OctorateMessageId));
        Assert.Equal([OtaMessageDirection.Inbound, OtaMessageDirection.Outbound], erasedMessages.Select(m => m.Direction));
        Assert.All(erasedMessages, message => Assert.Equal(Now.AddHours(-3), message.SentAt));

        var theirMessage = await db.OtaMessages.SingleAsync(m => m.ThreadId == theirs.Id);
        Assert.Equal(("Siamo in due", "Anna Neri"), (theirMessage.Text, theirMessage.SenderName));
        Assert.Null((await db.OtaMessageThreads.SingleAsync(t => t.Id == theirs.Id)).AnonymizedAt);
        var inquiryMessage = await db.OtaMessages.SingleAsync(m => m.ThreadId == inquiry.Id);
        Assert.Equal("Avete posto a Pasqua?", inquiryMessage.Text);
        Assert.Equal("Un Altro Ospite", (await db.OtaMessageThreads.SingleAsync(t => t.Id == inquiry.Id)).GuestDisplayName);

        // Idempotent: nothing is left to remove.
        var again = await eraser.AnonymizeAsync(await db.Guests.SingleAsync(g => g.Id == erased.Id), Now.AddDays(1), CancellationToken.None);
        Assert.False(again.Changed);
        Assert.Equal(Now, (await db.OtaMessageThreads.AsNoTracking().SingleAsync(t => t.Id == mine.Id)).AnonymizedAt);
    }

    [Fact]
    public async Task AnonymizedThread_GetsNoWordsBackFromTheNextRead()
    {
        var h = new MessageSyncHarness();
        var guest = new Guest { OrgId = MessageSyncHarness.OrgA, FirstName = "Giulietta", LastName = "Verdi", Email = "giulietta@example.com" };
        await using (var seed = h.NewDb())
        {
            seed.Guests.Add(guest);
            seed.Bookings.Add(NewBooking(MessageSyncHarness.OrgA, h.PropertyId, guest.Id, "R-4711"));
            await seed.SaveChangesAsync();
        }

        h.Client.Setup(c => c.GetChatThreadAsync(MessageSyncHarness.Accommodation, "9001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(MessageSyncHarness.Thread("9001"));
        h.Client.Setup(c => c.GetChatMessagesAsync(MessageSyncHarness.Accommodation, "9001", It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MessageSyncHarness.Inbound("70001", "9001", "Prima dell'erasure")]);
        await using (var db = h.NewDb())
            await h.Service(db).SyncThreadAsync(MessageSyncHarness.OrgA, MessageSyncHarness.Accommodation, "9001", null, CancellationToken.None);

        var linked = await h.ReadAsync(db => db.OtaMessageThreads.SingleAsync());
        Assert.NotNull(linked.BookingId);
        Assert.Equal("Giulietta Verdi", linked.GuestDisplayName);

        await using (var db = h.NewDb())
        {
            var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);
            await eraser.AnonymizeAsync(await db.Guests.SingleAsync(), Now, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        h.Client.Setup(c => c.GetChatMessagesAsync(MessageSyncHarness.Accommodation, "9001", It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                MessageSyncHarness.Inbound("70001", "9001", "Prima dell'erasure"),
                MessageSyncHarness.Inbound("70002", "9001", "Dopo l'erasure, scrivetemi a giulietta@example.com") with
                {
                    AttachmentUrl = "https://resx.example.test/doc-2.jpg",
                    AttachmentContentType = "image/jpeg",
                },
            ]);
        await using (var db = h.NewDb())
            await h.Service(db).SyncThreadAsync(MessageSyncHarness.OrgA, MessageSyncHarness.Accommodation, "9001", null, CancellationToken.None);

        var thread = await h.ReadAsync(db => db.OtaMessageThreads.SingleAsync());
        var messages = await h.ReadAsync(db => db.OtaMessages.OrderBy(m => m.OctorateMessageId).ToListAsync());
        Assert.Equal(GuestDataEraser.AnonymizedName, thread.GuestDisplayName);
        Assert.NotNull(thread.AnonymizedAt);
        Assert.Equal(2, messages.Count);
        Assert.All(messages, message =>
        {
            Assert.Equal(string.Empty, message.Text);
            Assert.Equal(GuestDataEraser.AnonymizedName, message.SenderName);
            Assert.Null(message.AttachmentUrl);
        });
    }

    [Fact]
    public async Task Retention_AnonymizesTheCopyWhenTheStayDataExpires_AndOnlyThen()
    {
        await using var db = NewDb($"ota-retention-{Guid.NewGuid():N}");
        var orgId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var guest = new Guest { OrgId = orgId, FirstName = "Giulietta", LastName = "Verdi", Email = "giulietta@example.com" };
        var old = NewBooking(orgId, propertyId, guest.Id, "R-1", new DateTime(2020, 1, 10, 0, 0, 0, DateTimeKind.Utc));
        var recent = NewBooking(orgId, propertyId, guest.Id, "R-2", new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        var open = NewBooking(orgId, propertyId, guest.Id, "R-3", new DateTime(2019, 6, 1, 0, 0, 0, DateTimeKind.Utc), BookingStatus.Confirmed);
        db.Guests.Add(guest);
        db.Bookings.AddRange(old, recent, open);
        var due = NewThread(orgId, old.Id, "1", "Ospite Uno");
        var notYet = NewThread(orgId, recent.Id, "2", "Ospite Due");
        var stillOpen = NewThread(orgId, open.Id, "3", "Ospite Tre");
        var oldInquiry = NewThread(orgId, null, "4", "Ospite Quattro", lastMessageAt: new DateTime(2020, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        var newInquiry = NewThread(orgId, null, "5", "Ospite Cinque", lastMessageAt: new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        db.OtaMessageThreads.AddRange(due, notYet, stillOpen, oldInquiry, newInquiry);
        foreach (var thread in new[] { due, notYet, stillOpen, oldInquiry, newInquiry })
            db.OtaMessages.Add(NewMessage(thread, $"m{thread.OctorateThreadId}", OtaMessageDirection.Inbound, thread.GuestDisplayName!, "Parole di " + thread.GuestDisplayName, null));
        await db.SaveChangesAsync();

        var clock = new FixedTimeProvider(new DateTimeOffset(Now));
        var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);

        var notConfigured = new OtaMessageRetentionService(
            db, eraser, Microsoft.Extensions.Options.Options.Create(new GdprOptions()), clock, NullLogger<OtaMessageRetentionService>.Instance);
        var idle = await notConfigured.ApplyRetentionAsync();
        Assert.Equal(new OtaMessageRetentionResult(false, 0, 0), idle);
        Assert.Equal(0, await db.OtaMessageThreads.CountAsync(t => t.AnonymizedAt != null));

        var options = new GdprOptions
        {
            Retention = new GdprRetentionOptions
            {
                AlloggiatiData = new RetentionPeriodOptions { Years = 5, Source = "decision of the product owner" },
            },
        };
        var service = new OtaMessageRetentionService(
            db, eraser, Microsoft.Extensions.Options.Options.Create(options), clock, NullLogger<OtaMessageRetentionService>.Instance);

        var first = await service.ApplyRetentionAsync();

        Assert.Equal(new OtaMessageRetentionResult(true, 2, 2), first);
        db.ChangeTracker.Clear();
        var anonymized = await db.OtaMessageThreads.Where(t => t.AnonymizedAt != null).Select(t => t.OctorateThreadId).OrderBy(id => id).ToListAsync();
        Assert.Equal(["1", "4"], anonymized);
        Assert.All(
            await db.OtaMessages.Where(m => m.ThreadId == due.Id || m.ThreadId == oldInquiry.Id).ToListAsync(),
            message => Assert.Equal((string.Empty, GuestDataEraser.AnonymizedName), (message.Text, message.SenderName)));
        Assert.All(
            await db.OtaMessages.Where(m => m.ThreadId == notYet.Id || m.ThreadId == stillOpen.Id || m.ThreadId == newInquiry.Id).ToListAsync(),
            message => Assert.StartsWith("Parole di", message.Text, StringComparison.Ordinal));

        var second = await service.ApplyRetentionAsync();
        Assert.Equal(new OtaMessageRetentionResult(true, 0, 0), second);
    }

    [Fact]
    public async Task AThreadCopiedAfterTheErasureOfItsGuest_IsStoredAnonymous_Test()
    {
        var h = new MessageSyncHarness();
        var acc = MessageSyncHarness.Accommodation;
        var booking = await SeedBookingAsync(h, "R-4711", erased: true);
        h.Client.Setup(c => c.GetChatThreadAsync(acc, "9001", It.IsAny<CancellationToken>())).ReturnsAsync(MessageSyncHarness.Thread("9001"));
        h.Client.Setup(c => c.GetChatMessagesAsync(acc, "9001", It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([WithWords("70001", "9001", "Il mio telefono e 333 1234567")]);

        SyncResult result;
        await using (var db = h.NewDb())
            result = await h.Service(db).SyncThreadAsync(MessageSyncHarness.OrgA, acc, "9001", null, CancellationToken.None);

        Assert.Equal(new SyncResult(1, 1, 0, 0), result);
        var thread = await h.ReadAsync(db => db.OtaMessageThreads.SingleAsync());
        var message = await h.ReadAsync(db => db.OtaMessages.SingleAsync());
        Assert.Equal(booking.Id, thread.BookingId);
        Assert.NotNull(thread.AnonymizedAt);
        Assert.Equal(GuestDataEraser.AnonymizedName, thread.GuestDisplayName);
        AssertAnonymous(message);

        Assert.Equal(OtaMessageDirection.Inbound, message.Direction);
        Assert.Equal(1, thread.UnreadCount);
        Assert.Equal(OtaMessageDirection.Inbound, thread.LastMessageDirection);
    }

    [Fact]
    public async Task AThreadLinkedAfterTheErasureOfItsGuest_LosesWhatItHolds_Test()
    {
        var h = new MessageSyncHarness();
        var acc = MessageSyncHarness.Accommodation;
        foreach (var (threadId, reservation) in new[] { ("9200", "R-9200"), ("9300", "R-9300") })
        {
            var id = threadId;
            h.Client.Setup(c => c.GetChatThreadAsync(acc, id, It.IsAny<CancellationToken>())).ReturnsAsync(MessageSyncHarness.Thread(id, reservationId: reservation));
            h.Client.Setup(c => c.GetChatMessagesAsync(acc, id, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([WithWords($"7{id}", id, "Arriviamo alle 22, il mio numero e 333 1234567")]);
            await using var db = h.NewDb();
            await h.Service(db).SyncThreadAsync(MessageSyncHarness.OrgA, acc, id, null, CancellationToken.None);
        }

        var copied = await h.ReadAsync(db => db.OtaMessageThreads.ToListAsync());
        Assert.All(copied, thread => Assert.Null(thread.BookingId));
        Assert.All(copied, thread => Assert.Null(thread.AnonymizedAt));
        Assert.All(await h.ReadAsync(db => db.OtaMessages.ToListAsync()), message => Assert.StartsWith("Arriviamo", message.Text, StringComparison.Ordinal));

        var erasedBooking = await SeedBookingAsync(h, "R-9200", erased: true);
        var keptBooking = await SeedBookingAsync(h, "R-9300", erased: false);
        h.Client.Setup(c => c.GetRecentChatMessagesAsync(acc, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await using (var db = h.NewDb())
            await h.Service(db).ReconcileRecentAsync(MessageSyncHarness.OrgA, CancellationToken.None);

        var threads = await h.ReadAsync(db => db.OtaMessageThreads.ToDictionaryAsync(t => t.OctorateThreadId));
        var messages = await h.ReadAsync(db => db.OtaMessages.ToDictionaryAsync(m => m.OctorateMessageId!));
        Assert.Equal(erasedBooking.Id, threads["9200"].BookingId);
        Assert.NotNull(threads["9200"].AnonymizedAt);
        Assert.Equal(GuestDataEraser.AnonymizedName, threads["9200"].GuestDisplayName);
        AssertAnonymous(messages["79200"]);

        Assert.Equal(keptBooking.Id, threads["9300"].BookingId);
        Assert.Null(threads["9300"].AnonymizedAt);
        Assert.Equal("Giulietta Verdi", threads["9300"].GuestDisplayName);
        Assert.StartsWith("Arriviamo", messages["79300"].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AThreadReadAgainWhenItsBookingIsThere_AndTheGuestWasErased_LosesWhatItHolds_Test()
    {
        var h = new MessageSyncHarness();
        var acc = MessageSyncHarness.Accommodation;
        h.Client.Setup(c => c.GetChatThreadAsync(acc, "9200", It.IsAny<CancellationToken>())).ReturnsAsync(MessageSyncHarness.Thread("9200", reservationId: "R-9200"));
        h.Client.Setup(c => c.GetChatMessagesAsync(acc, "9200", It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([WithWords("79200", "9200", "Prima della prenotazione")]);
        await using (var db = h.NewDb())
            await h.Service(db).SyncThreadAsync(MessageSyncHarness.OrgA, acc, "9200", null, CancellationToken.None);
        Assert.Equal("Prima della prenotazione", (await h.ReadAsync(db => db.OtaMessages.SingleAsync())).Text);

        var booking = await SeedBookingAsync(h, "R-9200", erased: true);
        h.Client.Setup(c => c.GetChatMessagesAsync(acc, "9200", It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([WithWords("79200", "9200", "Prima della prenotazione"), WithWords("79201", "9200", "Dopo la prenotazione")]);
        await using (var db = h.NewDb())
            await h.Service(db).SyncThreadAsync(MessageSyncHarness.OrgA, acc, "9200", null, CancellationToken.None);

        var thread = await h.ReadAsync(db => db.OtaMessageThreads.SingleAsync());
        var messages = await h.ReadAsync(db => db.OtaMessages.OrderBy(m => m.OctorateMessageId).ToListAsync());
        Assert.Equal(booking.Id, thread.BookingId);
        Assert.NotNull(thread.AnonymizedAt);
        Assert.Equal(GuestDataEraser.AnonymizedName, thread.GuestDisplayName);
        Assert.Equal(["79200", "79201"], messages.Select(m => m.OctorateMessageId));
        Assert.All(messages, AssertAnonymous);
    }

    /// <summary>
    /// PROOF TEST: privacy rule (ADR-032-R13). A read of the channel manager that ran while the guest was erased can store a message in a thread the
    /// erasure has just marked (the erasure takes no lock of the sync): the mark is there and a name and a link are too. The next erasure of the guest
    /// empties that message and leaves the mark, and the messages that were clean, as they were; after it nothing is left to do.
    /// </summary>
    [Fact]
    public async Task AMessageStoredInAMarkedThreadByARacingRead_IsEmptiedByTheNextErasure_Test()
    {
        await using var db = NewDb($"ota-race-erasure-{Guid.NewGuid():N}");
        var orgId = Guid.NewGuid();
        var guest = new Guest { OrgId = orgId, FirstName = "Giulietta", LastName = "Verdi", Email = "giulietta@example.com" };
        var booking = NewBooking(orgId, Guid.NewGuid(), guest.Id, "R-1");
        var markedAt = Now.AddHours(-2);
        var thread = NewThread(orgId, booking.Id, "1", GuestDataEraser.AnonymizedName);
        thread.AnonymizedAt = markedAt;
        db.Guests.Add(guest);
        db.Bookings.Add(booking);
        db.OtaMessageThreads.Add(thread);
        db.OtaMessages.AddRange(
            NewMessage(thread, "10", OtaMessageDirection.Inbound, GuestDataEraser.AnonymizedName, string.Empty, null),
            NewMessage(thread, "11", OtaMessageDirection.Inbound, "Giulietta Verdi", "Il mio telefono e 333 1234567", "https://resx.example.test/doc-1.jpg"));
        await db.SaveChangesAsync();
        var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);

        var outcome = await eraser.AnonymizeAsync(guest, Now, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.True(outcome.Changed);
        db.ChangeTracker.Clear();
        Assert.All(await db.OtaMessages.ToListAsync(), AssertAnonymous);
        Assert.Equal(markedAt, (await db.OtaMessageThreads.SingleAsync()).AnonymizedAt);

        var again = await eraser.AnonymizeAsync(await db.Guests.SingleAsync(), Now.AddDays(1), CancellationToken.None);
        Assert.False(again.Changed);
    }

    /// <summary>
    /// The same race, found by the nightly retention: a marked conversation that holds a name or a link again is emptied again, whether or not a period
    /// is configured (it is no decision of the retention), the conversations that are clean are not touched, and a second run finds nothing.
    /// </summary>
    [Fact]
    public async Task AMessageStoredInAMarkedThreadByARacingRead_IsEmptiedByTheRetentionWhateverItsPeriod_Test()
    {
        await using var db = NewDb($"ota-race-retention-{Guid.NewGuid():N}");
        var orgId = Guid.NewGuid();
        var markedAt = Now.AddHours(-2);
        var racing = NewThread(orgId, null, "1", GuestDataEraser.AnonymizedName);
        var tidy = NewThread(orgId, null, "2", GuestDataEraser.AnonymizedName);
        foreach (var thread in new[] { racing, tidy })
            thread.AnonymizedAt = markedAt;

        db.OtaMessageThreads.AddRange(racing, tidy);
        db.OtaMessages.AddRange(
            NewMessage(racing, "10", OtaMessageDirection.Inbound, "Giulietta Verdi", "Il mio telefono e 333 1234567", null),
            NewMessage(racing, "11", OtaMessageDirection.Outbound, GuestDataEraser.AnonymizedName, string.Empty, "https://resx.example.test/doc-1.jpg"),
            NewMessage(tidy, "20", OtaMessageDirection.Inbound, GuestDataEraser.AnonymizedName, string.Empty, null));
        await db.SaveChangesAsync();
        var clock = new FixedTimeProvider(new DateTimeOffset(Now));
        var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);
        var service = new OtaMessageRetentionService(
            db, eraser, Microsoft.Extensions.Options.Options.Create(new GdprOptions()), clock, NullLogger<OtaMessageRetentionService>.Instance);

        var first = await service.ApplyRetentionAsync();

        Assert.Equal(new OtaMessageRetentionResult(false, 1, 2), first);
        db.ChangeTracker.Clear();
        Assert.All(await db.OtaMessages.Where(m => m.ThreadId == racing.Id).ToListAsync(), AssertAnonymous);
        var threads = await db.OtaMessageThreads.ToDictionaryAsync(t => t.OctorateThreadId);
        Assert.Equal(markedAt, threads["1"].AnonymizedAt);
        Assert.Equal(Now, threads["1"].UpdatedAt);
        Assert.Equal(Now.AddDays(-30), threads["2"].UpdatedAt);

        var second = await service.ApplyRetentionAsync();
        Assert.Equal(new OtaMessageRetentionResult(false, 0, 0), second);
    }

    /// <summary>
    /// PROOF TEST: privacy rule (E05/F04/US01, guest data erasure). The approval queue keeps a second copy of the words of the draft replies to a guest: the erasure of the guest empties the text, the
    /// host's edit and the reason of a rejection of the items of its conversations (an OTA thread of its bookings and the direct conversation of a booking), an item that still waited is
    /// closed as expired, and what the decision was stays; the items of another guest's conversation and an item of the org are not touched; a second erasure changes nothing.
    /// </summary>
    [Fact]
    public async Task GuestErasure_EmptiesTheApprovalQueueItemsOfItsConversations_Test()
    {
        await using var db = NewDb($"approval-erasure-{Guid.NewGuid():N}");
        var orgId = Guid.NewGuid();
        var erased = new Guest { OrgId = orgId, FirstName = "Giulietta", LastName = "Verdi", Email = "giulietta@example.com" };
        var other = new Guest { OrgId = orgId, FirstName = "Anna", LastName = "Neri", Email = "anna@example.com" };
        var propertyId = Guid.NewGuid();
        var erasedBooking = NewBooking(orgId, propertyId, erased.Id, "R-1");
        var otherBooking = NewBooking(orgId, propertyId, other.Id, "R-2");
        var mine = NewThread(orgId, erasedBooking.Id, "1", "Giulietta Verdi");
        var theirs = NewThread(orgId, otherBooking.Id, "2", "Anna Neri");
        db.Guests.AddRange(erased, other);
        db.Bookings.AddRange(erasedBooking, otherBooking);
        db.OtaMessageThreads.AddRange(mine, theirs);

        ApprovalQueueItem Item(string? threadKey, ApprovalStatus status, string text, string? edited = null, string? reason = null) => new()
        {
            OrgId = orgId,
            ItemType = threadKey is null ? ApprovalItemTypes.Campaign : ApprovalItemTypes.MessageDraft,
            ItemId = Guid.NewGuid(),
            ContentText = text,
            EditedContentText = edited,
            RejectionReason = reason,
            Status = status,
            ApprovedByUserId = status == ApprovalStatus.Pending ? null : "auth0|host",
            ApprovedAt = status == ApprovalStatus.Pending ? null : Now.AddDays(-1),
            ThreadKey = threadKey,
            CreatedAt = Now.AddDays(-2),
            ExpiresAt = Now.AddDays(5),
        };

        var waiting = Item(MessageThreadKey.ForOta(mine.Id).ToString(), ApprovalStatus.Pending, "Gentile Giulietta, la camera e pronta", "Gentile Giulietta Verdi");
        var sent = Item(MessageThreadKey.ForDirect(erasedBooking.Id).ToString(), ApprovalStatus.Approved, "Giulietta, il suo IBAN IT60X0542811101000000123456", "Giulietta, a sabato");
        var refused = Item(MessageThreadKey.ForOta(mine.Id).ToString(), ApprovalStatus.Rejected, "Una bozza per Giulietta", reason: "Troppo confidenziale con la signora Verdi");
        var theirItem = Item(MessageThreadKey.ForOta(theirs.Id).ToString(), ApprovalStatus.Pending, "Gentile Anna, la camera e pronta");
        var ofTheOrg = Item(null, ApprovalStatus.Pending, "Oggetto\n\nTesto di una campagna");
        db.ApprovalQueueItems.AddRange(waiting, sent, refused, theirItem, ofTheOrg);
        await db.SaveChangesAsync();
        var eraser = new GuestDataEraser(db, Mock.Of<IFileStorage>(), NullLogger<GuestDataEraser>.Instance);

        var outcome = await eraser.AnonymizeAsync(erased, Now, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.True(outcome.Changed);
        db.ChangeTracker.Clear();
        var items = await db.ApprovalQueueItems.AsNoTracking().ToDictionaryAsync(i => i.Id);
        foreach (var gone in new[] { waiting, sent, refused })
            Assert.Equal((string.Empty, (string?)null, (string?)null), (items[gone.Id].ContentText, items[gone.Id].EditedContentText, items[gone.Id].RejectionReason));

        Assert.Equal(ApprovalStatus.Expired, items[waiting.Id].Status);
        Assert.Equal((ApprovalStatus.Approved, "auth0|host", (DateTime?)Now.AddDays(-1)), (items[sent.Id].Status, items[sent.Id].ApprovedByUserId, items[sent.Id].ApprovedAt));
        Assert.Equal(ApprovalStatus.Rejected, items[refused.Id].Status);

        Assert.Equal((ApprovalStatus.Pending, "Gentile Anna, la camera e pronta"), (items[theirItem.Id].Status, items[theirItem.Id].ContentText));
        Assert.Equal((ApprovalStatus.Pending, "Oggetto\n\nTesto di una campagna"), (items[ofTheOrg.Id].Status, items[ofTheOrg.Id].ContentText));

        // Idempotent: nothing is left to remove.
        var again = await eraser.AnonymizeAsync(await db.Guests.SingleAsync(g => g.Id == erased.Id), Now.AddDays(1), CancellationToken.None);
        Assert.False(again.Changed);
    }

    private static async Task<Booking> SeedBookingAsync(MessageSyncHarness h, string reservationId, bool erased)
    {
        var guest = new Guest
        {
            OrgId = MessageSyncHarness.OrgA,
            FirstName = "Giulietta",
            LastName = "Verdi",
            Email = "giulietta@example.com",
            DataAnonymizedDate = erased ? Now : null,
            IsDeleted = erased,
        };
        var booking = NewBooking(MessageSyncHarness.OrgA, h.PropertyId, guest.Id, reservationId);
        await using var seed = h.NewDb();
        seed.Guests.Add(guest);
        seed.Bookings.Add(booking);
        await seed.SaveChangesAsync();
        return booking;
    }

    private static OctorateChatMessage WithWords(string id, string threadId, string text) =>
        MessageSyncHarness.Inbound(id, threadId, text) with { AttachmentUrl = "https://resx.example.test/doc-1.jpg", AttachmentContentType = "image/jpeg" };

    private static void AssertAnonymous(OtaMessage message)
    {
        Assert.Equal(string.Empty, message.Text);
        Assert.Equal(GuestDataEraser.AnonymizedName, message.SenderName);
        Assert.Null(message.AttachmentUrl);
        Assert.Null(message.AttachmentContentType);
    }

    private static AppDbContext NewDb(string databaseName) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(databaseName).Options, NullTenantContext.Instance);

    private static Booking NewBooking(
        Guid orgId,
        Guid propertyId,
        Guid guestId,
        string reservationId,
        DateTime? checkOut = null,
        BookingStatus status = BookingStatus.CheckedOut)
    {
        return new Booking
        {
            OrgId = orgId,
            PropertyId = propertyId,
            GuestId = guestId,
            CheckInDate = (checkOut ?? Now.AddDays(-5)).AddDays(-3),
            CheckOutDate = checkOut ?? Now.AddDays(-5),
            NumberOfGuests = 2,
            NumberOfAdults = 2,
            Status = status,
            Source = BookingSource.Airbnb,
            OctorateReservationId = reservationId,
        };
    }

    private static OtaMessageThread NewThread(Guid orgId, Guid? bookingId, string octorateThreadId, string guestName, DateTime? lastMessageAt = null) => new()
    {
        OrgId = orgId,
        BookingId = bookingId,
        OctorateThreadId = octorateThreadId,
        OctorateAccommodationId = "585492",
        ChannelSource = OtaChannel.Airbnb,
        Kind = bookingId is null ? OtaThreadKind.Request : OtaThreadKind.Reservation,
        GuestDisplayName = guestName,
        LastMessageAt = lastMessageAt ?? Now.AddHours(-3),
        LastMessageDirection = OtaMessageDirection.Inbound,
        CreatedAt = Now.AddDays(-30),
        UpdatedAt = Now.AddDays(-30),
    };

    private static OtaMessage NewMessage(
        OtaMessageThread thread,
        string octorateMessageId,
        OtaMessageDirection direction,
        string senderName,
        string text,
        string? attachmentUrl)
    {
        return new OtaMessage
        {
            OrgId = thread.OrgId,
            ThreadId = thread.Id,
            OctorateMessageId = octorateMessageId,
            Direction = direction,
            SenderName = senderName,
            Text = text,
            AttachmentUrl = attachmentUrl,
            AttachmentContentType = attachmentUrl is null ? null : "image/jpeg",
            SentAt = Now.AddHours(-3),
            DeliveryState = OtaMessageDeliveryState.Sent,
            Origin = direction == OtaMessageDirection.Inbound ? MessageOrigin.Guest : MessageOrigin.Person,
            CreatedAt = Now.AddHours(-3),
        };
    }
}
