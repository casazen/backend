using System.Text.Json.Serialization;
using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Messages.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Web.DTOs.Reviews;

namespace Casazen.Web.DTOs.Messages;

/// <summary>
/// One conversation in the list of the hub (<c>GET api/messages?includeOta=true</c>, E05/F02/US01/T01). <c>ThreadKey</c> is the opaque key every
/// other endpoint of the hub takes (<c>ota:{id}</c> or <c>direct:{bookingId}</c>); <c>Source</c> is <c>Direct</c> or <c>Ota</c>, <c>Channel</c> is
/// <c>Direct</c>, <c>Airbnb</c>, <c>Booking</c>, <c>Vrbo</c> or <c>Expedia</c>, <c>Kind</c> is <c>Reservation</c> or <c>Request</c> (no booking yet),
/// <c>State</c> is <c>Open</c>, <c>Closed</c> or <c>Archived</c>. A conversation of a channel whose listing has no confirmed mapping has no property:
/// <c>Unassigned</c> is true and only a caller who reaches every property sees it. <c>Preview</c> is the start of the last message (plain text, for
/// the host only, <c>null</c> for a message that is only a file); <c>LastMessageOrigin</c> is <c>Guest</c>, <c>Person</c>, <c>Assistant</c> or <c>Automation</c>.
/// <c>NeedsReply</c> is the conversation of the «Da rispondere» list: open, with the guest's message last.
/// Under the filter <c>kind=review</c> (E05/F06/US01/T03) a row is a review, not a conversation: <c>Source</c> is <c>Review</c> (the booking site) or <c>OtaReview</c> (a channel), <c>Kind</c> is <c>Review</c>,
/// <c>ThreadKey</c> is <c>review:{id}</c> or <c>otareview:{id}</c> and opens <c>GET api/messages/reviews/{threadKey}</c> (never the endpoints of a conversation), <c>LastMessageAt</c> is when the review
/// was published, <c>Preview</c> its first 120 characters (for the host only), <c>Rating</c> its stars and <c>NeedsReply</c> «published and not answered». The default view has no review.
/// </summary>
public sealed class MessageHubThreadDto
{
    public string ThreadKey { get; init; } = string.Empty;
    public MessageThreadSource Source { get; init; }
    public MessageHubChannel Channel { get; init; }
    public MessageHubThreadKind Kind { get; init; }
    public MessageHubThreadState State { get; init; }
    public Guid? PropertyId { get; init; }
    public string? BusinessNumber { get; init; }
    public string? PropertyName { get; init; }
    public bool Unassigned { get; init; }
    public Guid? BookingId { get; init; }
    public string? BookingCode { get; init; }
    public string? GuestName { get; init; }
    public DateOnly? CheckInDate { get; init; }
    public DateOnly? CheckOutDate { get; init; }
    public DateTime LastMessageAt { get; init; }
    public MessageOrigin? LastMessageOrigin { get; init; }
    public string? Preview { get; init; }
    public int UnreadCount { get; init; }
    public bool NeedsReply { get; init; }
    public decimal? Rating { get; init; }
    public string? SupplierName { get; init; }
    public BookingOrigin? BookingOrigin { get; init; }
    public string? PreviewAttachment { get; init; }

    public static MessageHubThreadDto From(MessageHubThreadSummary thread) => new()
    {
        ThreadKey = thread.Key.ToString(),
        Source = thread.Source,
        Channel = thread.Channel,
        Kind = thread.Kind,
        State = thread.State,
        PropertyId = thread.PropertyId,
        PropertyName = thread.PropertyName,
        BusinessNumber = thread.BusinessNumber,
        Unassigned = thread.Unassigned,
        BookingId = thread.BookingId,
        BookingCode = thread.BookingCode,
        GuestName = thread.GuestName,
        CheckInDate = thread.CheckInDate is { } checkIn ? RomeCalendar.DateInRome(checkIn) : null,
        CheckOutDate = thread.CheckOutDate is { } checkOut ? RomeCalendar.DateInRome(checkOut) : null,
        LastMessageAt = thread.LastMessageAt,
        LastMessageOrigin = thread.LastMessageOrigin,
        Preview = thread.Preview,
        UnreadCount = thread.UnreadCount,
        NeedsReply = thread.NeedsReply,
        Rating = thread.Rating,
        SupplierName = thread.SupplierName,
        BookingOrigin = thread.BookingOrigin,
        PreviewAttachment = thread.PreviewAttachment,
    };
}

public sealed class MessageHubUnreadDto
{
    public IReadOnlyList<MessageHubUnreadItemDto> Items { get; init; } = [];

    public static MessageHubUnreadDto From(IReadOnlyList<MessageHubUnreadThread> threads) => new()
    {
        Items = threads.Select(t => new MessageHubUnreadItemDto(t.Key.ToString(), t.BookingId, t.UnreadCount)).ToList(),
    };
}

public sealed record MessageHubUnreadItemDto(string ThreadKey, Guid? BookingId, int UnreadCount);

public sealed class MessageReadDto
{
    public string ThreadKey { get; init; } = string.Empty;
    public int UnreadCount { get; init; }

    public static MessageReadDto From(MessageHubReadResult result) => new()
    {
        ThreadKey = result.Key.ToString(),
        UnreadCount = result.UnreadCount,
    };
}

public sealed class MessageAttachmentDto
{
    public string ContentType { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }
}

/// <summary>
/// A message of a conversation. <c>Direction</c> is <c>Inbound</c> (the guest) or <c>Outbound</c> (the host side); <c>Origin</c> is <c>Guest</c>,
/// <c>Person</c>, <c>Assistant</c> or <c>Automation</c> (an automatic message of CasaZen that no person wrote, such as the check-in link: never shown as
/// a person's), and <c>RuleCode</c> the situation an assistant message answered. <c>DeliveryState</c> is where an outbound message
/// of a channel is on its way: <c>Created</c>, <c>WaitingAuthorization</c>, <c>Sent</c>, <c>Error</c> or <c>ManualVerify</c> (a person checks on the
/// channel before it is sent again); it is absent on the others. <c>Text</c> is plain text, to be shown as text.
/// </summary>
public sealed class MessageHubMessageDto
{
    public Guid Id { get; init; }
    public OtaMessageDirection Direction { get; init; }
    public MessageOrigin Origin { get; init; }
    public string? RuleCode { get; init; }
    public string? SenderName { get; init; }
    public string Text { get; init; } = string.Empty;
    public DateTime SentAt { get; init; }
    public DateTime? ReadAt { get; init; }
    public OtaMessageDeliveryState? DeliveryState { get; init; }
    public MessageAttachmentDto? Attachment { get; init; }
    public MessageAuthorKind AuthorKind { get; init; }
    public string? AuthorName { get; init; }
    public MessageTemplateRefDto? Template { get; init; }
    public MessageAgentRefDto? Agent { get; init; }

    public static MessageHubMessageDto From(MessageHubMessage message) => new()
    {
        AuthorKind = MessageAuthorKinds.Of(message.Origin),
        AuthorName = message.Origin == MessageOrigin.Person ? message.SenderName : null,
        Template = message.TemplateId is { } templateId && message.TemplateName is { } templateName
            ? new MessageTemplateRefDto(templateId, templateName)
            : null,
        Agent = message.Agent is { } agent ? new MessageAgentRefDto(agent.Name, agent.RunId) : null,
        Id = message.Id,
        Direction = message.Direction,
        Origin = message.Origin,
        RuleCode = message.RuleCode,
        SenderName = message.SenderName,
        Text = message.Text,
        SentAt = message.SentAt,
        ReadAt = message.ReadAt,
        DeliveryState = message.DeliveryState,
        Attachment = message.AttachmentContentType is { } type
            ? new MessageAttachmentDto { ContentType = type, FileName = message.AttachmentFileName, Kind = message.AttachmentKind }
            : null,
    };
}

public sealed record MessageTemplateRefDto(Guid Id, string Name);

public sealed record MessageAgentRefDto(string Name, Guid RunId);

public sealed class MessageBookingAmountsDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Total { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Paid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Commission { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Net { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Balance { get; init; }

    public static MessageBookingAmountsDto From(MessageBookingAmounts amounts) => new()
    {
        Total = amounts.Total,
        Paid = amounts.Paid,
        Commission = amounts.Commission,
        Net = amounts.Net,
        Balance = amounts.Balance,
    };
}

public sealed class MessageBookingCardDto
{
    public Guid BookingId { get; init; }
    public string BookingCode { get; init; } = string.Empty;
    public string GuestName { get; init; } = string.Empty;
    public DateOnly CheckInDate { get; init; }
    public DateOnly CheckOutDate { get; init; }
    public int Guests { get; init; }
    public int Adults { get; init; }
    public int Children { get; init; }
    public BookingStatus Status { get; init; }
    public BookingSource Source { get; init; }
    public string? ChannelLabel { get; init; }
    public BookingOrigin Origin { get; init; }
    public string Currency { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MessageBookingAmountsDto? Amounts { get; init; }

    public static MessageBookingCardDto From(MessageBookingCard card) => new()
    {
        BookingId = card.BookingId,
        BookingCode = card.BookingCode,
        GuestName = card.GuestName,
        CheckInDate = RomeCalendar.DateInRome(card.CheckInDate),
        CheckOutDate = RomeCalendar.DateInRome(card.CheckOutDate),
        Guests = card.Guests,
        Adults = card.Adults,
        Children = card.Children,
        Status = card.Status,
        Source = card.Source,
        ChannelLabel = card.ChannelLabel,
        Origin = card.Origin,
        Currency = card.Currency,
        Amounts = card.Amounts is null ? null : MessageBookingAmountsDto.From(card.Amounts),
    };
}

public sealed class MessageCustomerDto
{
    public Guid GuestId { get; init; }
}

/// <summary>
/// What the host may do in the conversation. All false with <c>Reason</c> <c>mapping_not_confirmed</c> while the listing of a conversation of a
/// channel has no confirmed mapping (it can be read, not answered), with <c>chat_not_licensed</c> while the chat of its listing is not in the license
/// (a reply would be refused: the reply box says so; E23/F01/US01/T03), and with <c>thread_closed</c> for a direct thread past the seventh day after the
/// check-out. <c>ContactDetailsAllowed</c> is false in an Airbnb request (no link, address or number before the booking); the attachments and the
/// automatic answer are false until the policy of each channel is confirmed.
/// </summary>
public sealed class MessageThreadActionsDto
{
    public bool CanReply { get; init; }
    public bool ContactDetailsAllowed { get; init; }
    public bool AttachmentsAllowed { get; init; }
    public bool AutoReplyAllowed { get; init; }
    public string? Reason { get; init; }

    public static MessageThreadActionsDto From(MessageThreadActions actions) => new()
    {
        CanReply = actions.CanReply,
        ContactDetailsAllowed = actions.ContactDetailsAllowed,
        AttachmentsAllowed = actions.AttachmentsAllowed,
        AutoReplyAllowed = actions.AutoReplyAllowed,
        Reason = actions.Reason,
    };
}

public sealed class MessageThreadDto
{
    public string ThreadKey { get; init; } = string.Empty;
    public MessageThreadSource Source { get; init; }
    public MessageHubChannel Channel { get; init; }
    public MessageHubThreadKind Kind { get; init; }
    public MessageHubThreadState State { get; init; }
    public Guid? PropertyId { get; init; }
    public string? ContactNumber { get; init; }
    public string? BusinessNumber { get; init; }
    public string? PropertyName { get; init; }
    public bool Unassigned { get; init; }
    public string? GuestName { get; init; }
    public string? VisitorEmail { get; init; }
    public int UnreadCount { get; init; }
    public bool NeedsReply { get; init; }
    public bool Anonymized { get; init; }
    public MessageBookingCardDto? Booking { get; init; }
    public MessageCustomerDto? Customer { get; init; }
    public MessageThreadActionsDto AllowedActions { get; init; } = new();
    public IReadOnlyList<MessageHubMessageDto> Messages { get; init; } = [];
    public bool HasEarlierMessages { get; init; }

    public static MessageThreadDto From(MessageThreadView thread) => new()
    {
        ThreadKey = thread.Key.ToString(),
        Source = thread.Source,
        Channel = thread.Channel,
        Kind = thread.Kind,
        State = thread.State,
        PropertyId = thread.PropertyId,
        PropertyName = thread.PropertyName,
        BusinessNumber = thread.BusinessNumber,
        ContactNumber = thread.ContactNumber,
        Unassigned = thread.Unassigned,
        GuestName = thread.GuestName,
        VisitorEmail = thread.VisitorEmail,
        UnreadCount = thread.UnreadCount,
        NeedsReply = thread.NeedsReply,
        Anonymized = thread.Anonymized,
        Booking = thread.Booking is null ? null : MessageBookingCardDto.From(thread.Booking),
        Customer = thread.CustomerGuestId is { } guestId ? new MessageCustomerDto { GuestId = guestId } : null,
        AllowedActions = MessageThreadActionsDto.From(thread.Actions),
        Messages = thread.Messages.Select(MessageHubMessageDto.From).ToList(),
        HasEarlierMessages = thread.HasEarlierMessages,
    };
}

/// <summary>
/// The chat of each listing the caller reaches (<c>GET api/messages/channel-status</c>, E23/F01/US01/T03): one item per listing with a confirmed mapping, with its property,
/// its <c>Status</c> (<c>pending_sync</c>, <c>available</c>, <c>waiting_permission</c> when the chat module is not in the license of the listing yet, <c>error</c> for any other failure of the last
/// pass) and <c>LastCheckedAt</c>, the instant of the last pass that reached it (<c>null</c> while none did). It is how the inbox says «this listing has no chat yet» instead of
/// showing an empty list. No name of a guest, no address, no code of the channel manager.
/// </summary>
public sealed class MessageChannelStatusDto
{
    public IReadOnlyList<MessageChannelStatusItemDto> Items { get; init; } = [];

    public static MessageChannelStatusDto From(IReadOnlyList<MessageChannelStatus> statuses) => new()
    {
        Items = statuses.Select(s => new MessageChannelStatusItemDto(s.PropertyId, s.PropertyName, s.Status, s.LastCheckedAt)).ToList(),
    };
}

public sealed record MessageChannelStatusItemDto(Guid PropertyId, string PropertyName, string Status, DateTime? LastCheckedAt);

/// <summary>
/// One review of the hub (<c>GET api/messages/reviews/{threadKey}</c>, E05/F06/US01/T03, NF-69): the stars and the categories, the words of the guest, the host's reply and where it stands, the
/// host's own review (<c>null</c> for a review of the booking site, which has none) with its window, the booking card, the link to the customer and what the host may do now
/// (<c>Capabilities</c>: for a review of a channel the table of the channel narrowed by the connector and the listing, with the reason; for one of the booking site a reply once and no review of the host).
/// <c>Source</c> is <c>Review</c> (the booking site) or <c>OtaReview</c> (a channel). The words of the guest and of the host are personal data, shown as text only and never logged.
/// </summary>
public sealed class ReviewThreadDto
{
    public string ThreadKey { get; init; } = string.Empty;
    public MessageThreadSource Source { get; init; }
    public MessageHubChannel Channel { get; init; }
    public Guid PropertyId { get; init; }
    public string? PropertyName { get; init; }
    public Guid BookingId { get; init; }
    public string? GuestName { get; init; }
    public DateTime? PublishedAt { get; init; }
    public decimal? Rating { get; init; }
    public IReadOnlyList<ReviewCategoryRatingDto> CategoryRatings { get; init; } = [];
    public string? Text { get; init; }
    public ReviewReplyDto Reply { get; init; } = new();
    public OtaHostReviewDto? HostReview { get; init; }
    public MessageBookingCardDto? Booking { get; init; }
    public MessageCustomerDto? Customer { get; init; }
    public OtaReviewCapabilitiesDto Capabilities { get; init; } = new();
    public DateTime? LastSyncedAt { get; init; }
    public string? LastSyncError { get; init; }

    public static ReviewThreadDto From(ReviewThreadView review) => new()
    {
        ThreadKey = review.Key.ToString(),
        Source = review.Source,
        Channel = review.Channel,
        PropertyId = review.PropertyId,
        PropertyName = review.PropertyName,
        BookingId = review.BookingId,
        GuestName = review.GuestName,
        PublishedAt = review.PublishedAt,
        Rating = review.Rating,
        CategoryRatings = review.CategoryRatings.Select(ReviewCategoryRatingDto.From).ToList(),
        Text = review.Text,
        Reply = ReviewReplyDto.From(review.Reply),
        HostReview = review.HostReview is null ? null : OtaHostReviewDto.From(review.HostReview),
        Booking = review.Booking is null ? null : MessageBookingCardDto.From(review.Booking),
        Customer = review.CustomerGuestId is { } guestId ? new MessageCustomerDto { GuestId = guestId } : null,
        Capabilities = OtaReviewCapabilitiesDto.From(review.Capabilities),
        LastSyncedAt = review.LastSyncedAt,
        LastSyncError = review.LastSyncError,
    };
}

public sealed record MessageHubCountsDto(int Unread, int ToRespond, int Reviews, int Suppliers)
{
    public static MessageHubCountsDto From(MessageHubCounts counts) =>
        new(counts.Unread, counts.ToRespond, counts.Reviews, counts.Suppliers);
}

public sealed class MessageHubPageDto : PagedResultDto<MessageHubThreadDto>
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MessageHubCountsDto? Counts { get; set; }
}
