using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Marketing;
using Casazen.Infrastructure.Octorate;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Logging;
using Casazen.Tests.Unit.Services;
using Microsoft.Extensions.Caching.Memory;
using Moq;

namespace Casazen.Tests.Unit.Messages;

internal sealed class RecordingEmailQueue : IEmailQueue
{
    public List<(string? To, EmailContent Content, string Template)> Sent { get; } = [];

    public bool Accepts { get; set; } = true;

    public bool Enqueue(string? to, EmailContent content, string template)
    {
        Sent.Add((to, content, template));
        return Accepts;
    }
}

internal sealed class MessageReplyRig
{
    public MessageReplyRig(AppDbContext db, TimeProvider? clock = null, MarketingUnsubscribeLinks? unsubscribeLinks = null, ISuppressionService? suppression = null,
        Casazen.Core.Options.CrmOptions? crm = null)
    {
        Db = db;
        Flags = new TestFeatureFlags(FeatureFlags.OctorateConnector);
        Service = new MessageReplyService(
            db,
            Direct.Object,
            Mapping.Object,
            Client.Object,
            new OctorateOrgScope(NullTenantContext.Instance),
            Targets.Object,
            Flags,
            Emails,
            new ActivityLog(db),
            Cache,
            Log,
            clock ?? new FixedTimeProvider(MessageHubTestKit.Now),
            unsubscribeLinks: unsubscribeLinks,
            suppression: suppression,
            crmOptions: crm is null ? null : Microsoft.Extensions.Options.Options.Create(crm));
    }

    public AppDbContext Db { get; }

    public Mock<IOctorateApiClient> Client { get; } = new();

    public Mock<IGuestMessageService> Direct { get; } = new();

    public Mock<IChannelMappingService> Mapping { get; } = new();

    public Mock<IOctorateBookingTargets> Targets { get; } = new();

    public RecordingEmailQueue Emails { get; } = new();

    public CapturingLogger<MessageReplyService> Log { get; } = new();

    public TestFeatureFlags Flags { get; }

    public MemoryCache Cache { get; } = new(new MemoryCacheOptions());

    public MessageReplyService Service { get; }

    public void ChannelManagerAccepts(string messageId = "90001", OtaMessageDeliveryState state = OtaMessageDeliveryState.Sent) =>
        Client
            .Setup(c => c.SendChatMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctorateChatSendResult(messageId, state));

    public void NothingWasSent() =>
        Client.Verify(
            c => c.SendChatMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
}

internal static class MessageReplyScenario
{
    public const string GuestEmail = "mei.tanaka@guest-mail.example";

    public const string GuestPhone = "+81 90 1234 5678";

    public static async Task<Guest> AddGuestAsync(AppDbContext db, Guid orgId, string first, string last, string country = "IT")
    {
        var guest = new Guest
        {
            OrgId = orgId,
            FirstName = first,
            LastName = last,
            Email = $"{Guid.NewGuid():N}@example.com",
            Country = country,
        };
        db.Guests.Add(guest);
        await db.SaveChangesAsync();
        return guest;
    }

    public static async Task<Booking> AddBookingAsync(
        AppDbContext db,
        MessageHubWorld world,
        Guid propertyId,
        Guest guest,
        BookingSource source,
        string? octorateReservationId,
        DateTime? checkOut = null,
        BookingStatus status = BookingStatus.Confirmed,
        DateTime? checkInAt = null)
    {
        var checkIn = checkInAt ?? HostScopeScenario.Day(2026, 10, 20);
        var booking = new Booking
        {
            OrgId = world.Scope.OrgId,
            PropertyId = propertyId,
            GuestId = guest.Id,
            CheckInDate = checkIn,
            CheckOutDate = checkOut ?? checkIn.AddDays(3),
            NumberOfGuests = 2,
            NumberOfAdults = 2,
            Status = status,
            Source = source,
            OctorateReservationId = octorateReservationId,
            BasePrice = 200m,
            TotalPrice = 200m,
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return booking;
    }
}
