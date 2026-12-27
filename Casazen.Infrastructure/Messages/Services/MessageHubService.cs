using Casazen.Core.Authorization;
using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Platform;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Messages.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IMessageHubService"/>
/// <remarks>
/// <para><b>The list is one statement.</b> The direct threads (the same rows <see cref="IGuestMessageService.ListForHostAsync"/> lists, with the same
/// rules of openness and of «da rispondere») and the threads of the channels are projected to the same shape of plain columns, concatenated
/// (<c>UNION ALL</c>), filtered, ordered by the last message and paged in the database. Nothing encrypted is in that statement: the preview of the
/// last message is read for the rows of the page only, after it, so the text of an OTA message (encrypted at rest) is decrypted by the entity and
/// never searched. The scope of the caller is applied to each source before the projection (<c>InScope</c>): a restricted scope reaches the
/// threads of its properties and never one without a property.</para>
/// <para><b>Every method names the org of the scope</b> in its queries, on top of the tenant filter of the context, and answers 404 for what is
/// not there or is not within reach: the caller cannot tell the two apart.</para>
/// <para><b>Personal data.</b> The words, the names and the address of an attachment are never logged (only ids and counters), and the address never
/// leaves <see cref="OpenAttachmentAsync"/>: the thread detail asks the database only whether a message has a file, not where it is.</para>
/// </remarks>
public sealed partial class MessageHubService(
    AppDbContext db,
    IGuestMessageService guestMessages,
    IChannelMappingService channelMapping,
    IOtaAttachmentFetcher attachments,
    ILogger<MessageHubService> logger,
    TimeProvider? timeProvider = null,
    IOtaReviewService? otaReviews = null,
    IFeatureFlags? flags = null,
    WhatsAppChatService? whatsAppChat = null,
    OutsideDelivery? delivery = null) : IMessageHubService
{
    public const string ThreadNotFoundCode = "thread_not_found";

    public const string MessageNotFoundCode = "message_not_found";

    public const string AttachmentUnavailableCode = "attachment_unavailable";

    private bool WhatsAppEnabled => flags?.IsEnabled(FeatureFlags.WhatsAppHub) == true;

    private const int DirectSource = (int)MessageThreadSource.Direct;
    private const int OtaSource = (int)MessageThreadSource.Ota;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private StorefrontChatService Storefront => new(db, _clock);

    public async Task<MessageHubPage> ListAsync(
        HostScope scope,
        MessageHubFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(filter);
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, GuestMessageRules.MaxPageSize);
        var now = Now();

        var openFrom = RomeCalendar.TodayAt(new DateTimeOffset(now)).AddDays(-GuestMessageRules.ClosedAfterCheckOutDays);
        var reviewsOnly = filter.Kind == MessageHubThreadKind.Review;
        var rows = Filtered(reviewsOnly ? ReviewRows(scope, filter) : Rows(scope, openFrom, filter), filter, scope);

        var total = await rows.CountAsync(cancellationToken);
        if (total == 0)
            return new MessageHubPage([], 0, page, pageSize);

        var pageRows = await rows
            .OrderByDescending(r => r.LastMessageAt)
            .ThenBy(r => r.KeyId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var lastMessages = await LastMessagesAsync(scope.OrgId, pageRows, cancellationToken);
        var supplierNames = await SupplierNamesAsync(scope.OrgId, pageRows, cancellationToken);
        var ratings = new Dictionary<MessageThreadKey, decimal?>();
        if (reviewsOnly)
            await AddReviewPreviewsAsync(scope.OrgId, pageRows, lastMessages, ratings, cancellationToken);

        var items = pageRows
            .Select(r =>
            {
                var key = new MessageThreadKey((MessageThreadSource)r.Source, r.KeyId);
                return Summary(r, lastMessages.GetValueOrDefault(key), ratings.GetValueOrDefault(key), now,
                    r.Source == (int)MessageThreadSource.WhatsApp ? supplierNames.GetValueOrDefault(r.KeyId) : null);
            })
            .ToList();
        return new MessageHubPage(items, total, page, pageSize);
    }

    public async Task<MessageHubCounts> CountAsync(HostScope scope, MessageHubFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(filter);
        var shared = filter with { NeedsReply = null, Unread = null, Kind = null, Suppliers = null, SupplierId = null };
        var openFrom = RomeCalendar.TodayAt(new DateTimeOffset(Now())).AddDays(-GuestMessageRules.ClosedAfterCheckOutDays);

        Task<int> Count(MessageHubFilter view) => Filtered(Rows(scope, openFrom, view), view, scope).CountAsync(cancellationToken);

        // One DbContext: the counts run one after the other.
        var unread = await Count(shared with { Unread = true });
        var toRespond = await Count(shared with { NeedsReply = true });
        var suppliers = await Count(shared with { Suppliers = true, Unread = true });
        var unansweredReviews = shared with { NeedsReply = true };
        var reviews = await Filtered(ReviewRows(scope, unansweredReviews), unansweredReviews, scope).CountAsync(cancellationToken);
        return new MessageHubCounts(unread, toRespond, reviews, suppliers);
    }

    public async Task<MessageThreadView> GetThreadAsync(
        HostScope scope,
        MessageThreadKey key,
        bool includeAmounts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        if (key.IsReview || (key.Source == MessageThreadSource.WhatsApp && !WhatsAppEnabled))
            throw ThreadNotFound();

        if (key.Source == MessageThreadSource.WhatsApp)
            return await whatsAppChat!.GetForHostAsync(scope, key, cancellationToken);
        if (key.Source == MessageThreadSource.Storefront)
            return await Storefront.GetForHostAsync(scope, key, cancellationToken);

        return key.Source == MessageThreadSource.Ota
            ? await GetOtaThreadAsync(scope, key, includeAmounts, cancellationToken)
            : await GetDirectThreadAsync(scope, key, includeAmounts, cancellationToken);
    }

    public async Task<MessageHubReadResult> MarkReadAsync(
        HostScope scope,
        MessageThreadKey key,
        string? userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (key.IsReview || (key.Source == MessageThreadSource.WhatsApp && !WhatsAppEnabled))
            throw ThreadNotFound();

        if (key.Source == MessageThreadSource.WhatsApp)
            return await whatsAppChat!.MarkReadAsync(scope, key, cancellationToken);
        if (key.Source == MessageThreadSource.Storefront)
            return await Storefront.MarkReadAsync(scope, key, cancellationToken);

        if (key.Source == MessageThreadSource.Direct)
        {
            await DirectBookingAsync(scope, key.Id, cancellationToken);
            var view = await guestMessages.MarkReadAsync(key.Id, userId, cancellationToken);
            return new MessageHubReadResult(key, view.UnreadCount);
        }

        var thread = await db.OtaMessageThreads
            .AsNoTracking()
            .Where(t => t.OrgId == scope.OrgId && t.Id == key.Id)
            .InScope(scope)
            .Select(t => new { t.Id, t.OctorateThreadId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw ThreadNotFound();

        var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.OtaMessageThread, $"{scope.OrgId:N}:{thread.OctorateThreadId}"));
        await using (transaction)
        {
            var now = Now();
            var unread = await db.OtaMessages
                .Where(m => m.OrgId == scope.OrgId && m.ThreadId == thread.Id && m.Direction == OtaMessageDirection.Inbound && m.ReadAt == null)
                .ToListAsync(cancellationToken);
            foreach (var message in unread)
                message.ReadAt = now;

            var row = await db.OtaMessageThreads.FirstAsync(t => t.OrgId == scope.OrgId && t.Id == thread.Id, cancellationToken);
            row.UnreadCount = 0;
            row.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);

            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);

            logger.LogInformation("OTA thread {ThreadId} marked as read: {Count} messages", thread.Id, unread.Count);
        }

        return new MessageHubReadResult(key, 0);
    }

    public async Task<IReadOnlyList<MessageHubUnreadThread>> ListUnreadAsync(
        HostScope scope,
        bool includeOta,
        bool includeStorefront = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var items = (await guestMessages.ListUnreadForHostAsync(scope, cancellationToken))
            .Select(t => new MessageHubUnreadThread(MessageThreadKey.ForDirect(t.BookingId), t.BookingId, t.UnreadCount))
            .ToList();
        if (includeStorefront)
        {
            var storefront = await Storefront.InHostScope(scope).AsNoTracking()
                .Where(t => t.UnreadCount > 0)
                .OrderByDescending(t => t.LastMessageAt).ThenBy(t => t.Id)
                .Take(GuestMessageRules.UnreadThreadsMax)
                .Select(t => new { t.Id, t.UnreadCount })
                .ToListAsync(cancellationToken);
            items.AddRange(storefront.Select(t => new MessageHubUnreadThread(
                new MessageThreadKey(MessageThreadSource.Storefront, t.Id), null, t.UnreadCount)));
        }

        if (WhatsAppEnabled)
        {
            var whatsApp = await WhatsAppChatService.InHostScope(db, scope).AsNoTracking()
                .Where(t => t.UnreadCount > 0)
                .OrderByDescending(t => t.LastMessageAt).ThenBy(t => t.Id)
                .Take(GuestMessageRules.UnreadThreadsMax)
                .Select(t => new { t.Id, t.UnreadCount })
                .ToListAsync(cancellationToken);
            items.AddRange(whatsApp.Select(t => new MessageHubUnreadThread(
                new MessageThreadKey(MessageThreadSource.WhatsApp, t.Id), null, t.UnreadCount)));
        }

        if (!includeOta)
            return items;

        var ota = await db.OtaMessageThreads
            .AsNoTracking()
            .Where(t => t.OrgId == scope.OrgId && t.UnreadCount > 0 && !t.IsArchived)
            .InScope(scope)
            .OrderByDescending(t => t.LastMessageAt)
            .ThenBy(t => t.Id)
            .Take(GuestMessageRules.UnreadThreadsMax)
            .Select(t => new
            {
                t.Id,
                BookingId = t.BookingId != null && (t.PropertyId == null || t.Booking!.PropertyId == t.PropertyId) ? t.BookingId : null,
                t.UnreadCount,
            })
            .ToListAsync(cancellationToken);
        items.AddRange(ota.Select(t => new MessageHubUnreadThread(MessageThreadKey.ForOta(t.Id), t.BookingId, t.UnreadCount)));
        return items;
    }

    public async Task<OtaAttachmentContent> OpenAttachmentAsync(HostScope scope, Guid messageId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var message = await db.OtaMessages
            .AsNoTracking()
            .Where(m => m.OrgId == scope.OrgId && m.Id == messageId)
            .Select(m => new { m.ThreadId, m.AttachmentUrl })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw MessageNotFound();

        var reachable = await db.OtaMessageThreads
            .AsNoTracking()
            .Where(t => t.OrgId == scope.OrgId && t.Id == message.ThreadId)
            .InScope(scope)
            .AnyAsync(cancellationToken);
        if (!reachable)
            throw MessageNotFound();

        if (string.IsNullOrEmpty(message.AttachmentUrl))
            throw AttachmentUnavailable();

        var content = await attachments.FetchAsync(message.AttachmentUrl, cancellationToken);
        if (content is null)
        {
            logger.LogInformation("The attachment of message {MessageId} is no longer available", messageId);
            throw AttachmentUnavailable();
        }

        return content;
    }

    private IQueryable<HubRow> Rows(HostScope scope, DateTime openFrom, MessageHubFilter filter)
    {
        var orgId = scope.OrgId;

        var direct = db.GuestThreads
            .AsNoTracking()
            .Where(t => t.OrgId == orgId)
            .Where(GuestMessageRules.EligibleThreads(flags?.IsEnabled(FeatureFlags.GuestPortal) == true))
            .InScope(scope)
            .Select(t => new HubRow
            {
                Source = DirectSource,
                KeyId = t.BookingId,
                Channel = (int)MessageHubChannel.Direct,
                Kind = (int)MessageHubThreadKind.Reservation,
                PropertyId = t.PropertyId,
                PropertyName = t.Property.Name,
                BookingId = t.BookingId,
                BookingSource = t.Booking.Source,
                AttributionSource = t.Booking.AttributionSource,
                BookingCode = t.Booking.BookingCode,
                GuestName = t.Booking.Guest.FirstName + " " + t.Booking.Guest.LastName,
                CheckInDate = t.Booking.CheckInDate,
                CheckOutDate = t.Booking.CheckOutDate,
                BookingStatus = (int)t.Booking.Status,
                IsArchived = false,
                LastMessageAt = t.LastMessageAt,
                UnreadCount = db.GuestMessages.Count(m => m.ThreadId == t.Id
                    && m.Sender == GuestMessageSender.Guest
                    && (t.HostReadAt == null || m.CreatedAt > t.HostReadAt)),
                NeedsReply = t.LastGuestMessageAt != null
                    && (t.LastHostMessageAt == null || t.LastHostMessageAt < t.LastGuestMessageAt)
                    && t.Booking.CheckOutDate >= openFrom,
                BusinessNumber = null,
            });

        // The stay a conversation of a channel shows is the one at its own house: a conversation moved to another house by a new mapping must not carry
        // the stay it was linked to at the first one, which the caller may not reach (the detail applies the same rule). A conversation with no house is
        // listed to a scope that reaches every house, which may see any stay. The booking id, the code, the guest, the dates and the state of the
        // list, and so the filter by booking, all come from here.
        var waiting = db.OtaMessageThreads.Where(OtaThreadReplies.Waiting(db, openFrom, delivery ?? OutsideDelivery.Default)).Select(t => t.Id);
        var ota = db.OtaMessageThreads
            .AsNoTracking()
            .Where(t => t.OrgId == orgId)
            .InScope(scope)
            .Select(t => new { Thread = t, ShowsBooking = t.BookingId != null && (t.PropertyId == null || t.Booking!.PropertyId == t.PropertyId) })
            .Select(x => new HubRow
            {
                Source = OtaSource,
                KeyId = x.Thread.Id,
                Channel = (int)x.Thread.ChannelSource,
                Kind = (int)x.Thread.Kind,
                PropertyId = x.Thread.PropertyId,
                PropertyName = x.Thread.Property!.Name,
                BookingId = x.ShowsBooking ? x.Thread.BookingId : null,
                BookingSource = null,
                AttributionSource = null,
                BookingCode = x.ShowsBooking ? x.Thread.Booking!.BookingCode : null,
                GuestName = x.Thread.GuestDisplayName ?? (x.ShowsBooking ? x.Thread.Booking!.Guest.FirstName + " " + x.Thread.Booking!.Guest.LastName : null),
                CheckInDate = x.ShowsBooking ? (DateTime?)x.Thread.Booking!.CheckInDate : null,
                CheckOutDate = x.ShowsBooking ? (DateTime?)x.Thread.Booking!.CheckOutDate : null,
                BookingStatus = x.ShowsBooking ? (int?)x.Thread.Booking!.Status : null,
                IsArchived = x.Thread.IsArchived,
                LastMessageAt = x.Thread.LastMessageAt,
                UnreadCount = x.Thread.UnreadCount,
                NeedsReply = waiting.Contains(x.Thread.Id),
                BusinessNumber = null,
            });

        var storefront = Storefront.InHostScope(scope).AsNoTracking()
            .Select(t => new HubRow
            {
                Source = (int)MessageThreadSource.Storefront,
                KeyId = t.Id,
                Channel = (int)MessageHubChannel.Storefront,
                Kind = (int)MessageHubThreadKind.Request,
                PropertyId = t.PropertyId,
                PropertyName = t.Property.Name,
                BookingId = null,
                BookingSource = null,
                AttributionSource = null,
                BookingCode = null,
                GuestName = t.VisitorName,
                CheckInDate = null,
                CheckOutDate = null,
                BookingStatus = null,
                IsArchived = false,
                LastMessageAt = t.LastMessageAt,
                UnreadCount = t.UnreadCount,
                NeedsReply = t.NeedsReply,
                BusinessNumber = null,
            });

        var whatsApp = WhatsAppChatService.InHostScope(db, scope).AsNoTracking()
            .Select(t => new HubRow
            {
                Source = (int)MessageThreadSource.WhatsApp,
                KeyId = t.Id,
                Channel = (int)MessageHubChannel.WhatsApp,
                Kind = (int)MessageHubThreadKind.Request,
                PropertyId = null,
                PropertyName = null,
                BookingId = null,
                BookingSource = null,
                AttributionSource = null,
                BookingCode = null,
                GuestName = t.DisplayName,
                CheckInDate = null,
                CheckOutDate = null,
                BookingStatus = null,
                IsArchived = false,
                LastMessageAt = t.LastMessageAt,
                UnreadCount = t.UnreadCount,
                NeedsReply = t.NeedsReply,
                BusinessNumber = t.BusinessNumber,
            });

        var conversations = filter.IncludeOta ? direct.Concat(ota) : direct;
        if (filter.IncludeStorefront) conversations = conversations.Concat(storefront);
        return WhatsAppEnabled ? conversations.Concat(whatsApp) : conversations;
    }

    private IQueryable<HubRow> Filtered(IQueryable<HubRow> rows, MessageHubFilter filter, HostScope scope)
    {
        if (filter.NeedsReply is { } needsReply)
            rows = rows.Where(r => r.NeedsReply == needsReply);

        if (filter.PropertyId is { } propertyId)
            rows = rows.Where(r => r.PropertyId == propertyId);

        if (filter.Channel is { } channel)
        {
            var code = (int)channel;
            rows = rows.Where(r => r.Channel == code);
        }

        if (filter.BookingId is { } bookingId)
        {
            var bookings = db.Bookings.Where(b => b.OrgId == scope.OrgId && b.Id == bookingId).InScope(scope);
            rows = rows.Where(r => r.BookingId == bookingId || (r.Source == (int)MessageThreadSource.WhatsApp &&
                db.WhatsAppThreadLinks.Any(l => l.OrgId == scope.OrgId && l.ThreadId == r.KeyId && l.BookingId == bookingId)
                && bookings.Any()));
        }

        if (filter.Suppliers is not null || filter.SupplierId is not null)
        {
            var supplierId = filter.SupplierId;
            var linkedToSupplier = filter.Suppliers ?? true;
            // suppliers=false is every chat with no supplier: a supplierId narrows only the included set.
            var supplierThreads = db.WhatsAppThreadLinks.Where(l => l.OrgId == scope.OrgId && l.SupplierId != null);
            if (linkedToSupplier && supplierId is { } id)
                supplierThreads = supplierThreads.Where(l => l.SupplierId == id);
            rows = linkedToSupplier
                ? rows.Where(r => r.Source == (int)MessageThreadSource.WhatsApp && supplierThreads.Any(l => l.ThreadId == r.KeyId))
                : rows.Where(r => r.Source != (int)MessageThreadSource.WhatsApp || !supplierThreads.Any(l => l.ThreadId == r.KeyId));
        }

        if (filter.Unread is { } unread)
            rows = unread ? rows.Where(r => r.UnreadCount > 0) : rows.Where(r => r.UnreadCount == 0);

        if (filter.Kind is { } kind)
        {
            var code = (int)kind;
            rows = rows.Where(r => r.Kind == code);
        }

        var text = filter.Query?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            if (text.Length > MessageHubFilter.QueryMaxLength)
                text = text[..MessageHubFilter.QueryMaxLength];

            var lower = text.ToLowerInvariant();
            var code = BookingSearchRules.CodeFragment(text);
            var namedSupplierThreads = db.WhatsAppThreadLinks
                .Where(l => l.OrgId == scope.OrgId && l.SupplierId != null
                    && db.SupplierProfiles.Any(s => s.OrgId == l.SupplierId && s.LegalName.ToLower().Contains(lower)))
                .Select(l => l.ThreadId);
            if (code is null)
            {
                rows = rows.Where(r => (r.GuestName ?? string.Empty).ToLower().Contains(lower)
                    || (r.PropertyName ?? string.Empty).ToLower().Contains(lower)
                    || (r.Source == (int)MessageThreadSource.WhatsApp && namedSupplierThreads.Contains(r.KeyId)));
            }
            else
            {
                string fragment = code;
                rows = rows.Where(r => (r.GuestName ?? string.Empty).ToLower().Contains(lower)
                    || (r.PropertyName ?? string.Empty).ToLower().Contains(lower)
                    || (r.BookingCode ?? string.Empty).Contains(fragment)
                    || (r.Source == (int)MessageThreadSource.WhatsApp && namedSupplierThreads.Contains(r.KeyId)));
            }
        }

        return rows;
    }

    private async Task<Dictionary<MessageThreadKey, LastMessage>> LastMessagesAsync(
        Guid orgId,
        IReadOnlyList<HubRow> pageRows,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<MessageThreadKey, LastMessage>();

        var bookingIds = pageRows.Where(r => r.Source == DirectSource).Select(r => r.KeyId).ToList();
        if (bookingIds.Count > 0)
        {
            var lastIds = await db.GuestThreads
                .AsNoTracking()
                .Where(t => t.OrgId == orgId && bookingIds.Contains(t.BookingId))
                .Select(t => db.GuestMessages
                    .Where(m => m.ThreadId == t.Id)
                    .OrderByDescending(m => m.CreatedAt)
                    .ThenByDescending(m => m.Id)
                    .Select(m => (Guid?)m.Id)
                    .FirstOrDefault())
                .ToListAsync(cancellationToken);
            var ids = lastIds.OfType<Guid>().ToList();
            var messages = await db.GuestMessages
                .AsNoTracking()
                .Where(m => m.OrgId == orgId && ids.Contains(m.Id))
                .Select(m => new { m.Thread.BookingId, m.Sender, m.Origin, m.Text })
                .ToListAsync(cancellationToken);
            foreach (var m in messages)
            {
                result[MessageThreadKey.ForDirect(m.BookingId)] = new LastMessage(
                    m.Sender == GuestMessageSender.Guest ? MessageOrigin.Guest
                        : m.Origin is MessageOrigin.Assistant or MessageOrigin.Automation ? m.Origin : MessageOrigin.Person,
                    GuestMessageRules.Preview(m.Text));
            }
        }

        var threadIds = pageRows.Where(r => r.Source == OtaSource).Select(r => r.KeyId).ToList();
        if (threadIds.Count > 0)
        {
            var lastIds = await db.OtaMessageThreads
                .AsNoTracking()
                .Where(t => t.OrgId == orgId && threadIds.Contains(t.Id))
                .Select(t => db.OtaMessages
                    .Where(m => m.ThreadId == t.Id)
                    .OrderByDescending(m => m.SentAt)
                    .ThenByDescending(m => m.CreatedAt)
                    .ThenByDescending(m => m.Id)
                    .Select(m => (Guid?)m.Id)
                    .FirstOrDefault())
                .ToListAsync(cancellationToken);
            var ids = lastIds.OfType<Guid>().ToList();
            var messages = await db.OtaMessages
                .AsNoTracking()
                .Where(m => m.OrgId == orgId && ids.Contains(m.Id))
                .Select(m => new { m.ThreadId, m.Origin, m.Text })
                .ToListAsync(cancellationToken);
            foreach (var m in messages)
            {
                result[MessageThreadKey.ForOta(m.ThreadId)] = new LastMessage(
                    m.Origin,
                    string.IsNullOrWhiteSpace(m.Text) ? null : GuestMessageRules.Preview(m.Text));
            }
        }

        var storefrontIds = pageRows.Where(r => r.Source == (int)MessageThreadSource.Storefront).Select(r => r.KeyId).ToList();
        if (storefrontIds.Count > 0)
        {
            var latest = await db.StorefrontChatThreads.AsNoTracking()
                .Where(t => t.OrgId == orgId && storefrontIds.Contains(t.Id))
                .Select(t => t.Messages.Where(m => m.OrgId == orgId)
                    .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).FirstOrDefault())
                .ToListAsync(cancellationToken);
            foreach (var message in latest.OfType<StorefrontChatMessage>())
            {
                var key = new MessageThreadKey(MessageThreadSource.Storefront, message.ThreadId);
                var origin = message.Direction == OtaMessageDirection.Inbound ? MessageOrigin.Guest : MessageOrigin.Person;
                result[key] = new LastMessage(origin, GuestMessageRules.Preview(message.Text));
            }
        }

        var whatsAppIds = pageRows.Where(r => r.Source == (int)MessageThreadSource.WhatsApp).Select(r => r.KeyId).ToList();
        if (whatsAppIds.Count > 0)
        {
            var latest = await db.WhatsAppThreads.AsNoTracking()
                .Where(t => t.OrgId == orgId && whatsAppIds.Contains(t.Id))
                .Select(t => t.Messages.Where(m => m.OrgId == orgId)
                    .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).FirstOrDefault())
                .ToListAsync(cancellationToken);
            foreach (var message in latest.OfType<WhatsAppMessage>())
            {
                var key = new MessageThreadKey(MessageThreadSource.WhatsApp, message.ThreadId);
                var origin = message.Direction == OtaMessageDirection.Inbound ? MessageOrigin.Guest : MessageOrigin.Person;
                result[key] = new LastMessage(origin, GuestMessageRules.Preview(message.Text), message.MediaKind);
            }
        }

        return result;
    }

    private async Task<Dictionary<Guid, string>> SupplierNamesAsync(Guid orgId, IReadOnlyList<HubRow> pageRows, CancellationToken cancellationToken)
    {
        var whatsAppIds = pageRows.Where(r => r.Source == (int)MessageThreadSource.WhatsApp).Select(r => r.KeyId).ToList();
        if (whatsAppIds.Count == 0)
            return [];

        var links = await db.WhatsAppThreadLinks.AsNoTracking()
            .Where(l => l.OrgId == orgId && whatsAppIds.Contains(l.ThreadId) && l.SupplierId != null)
            .Join(db.SupplierProfiles.AsNoTracking(), l => l.SupplierId!.Value, s => s.OrgId, (l, s) => new { l.ThreadId, s.LegalName })
            .ToListAsync(cancellationToken);
        return links
            .GroupBy(l => l.ThreadId)
            .Select(g => (g.Key, Name: g.Select(l => l.LegalName.Trim()).Where(n => n.Length > 0).Order(StringComparer.Ordinal).FirstOrDefault()))
            .Where(x => x.Name is not null)
            .ToDictionary(x => x.Key, x => x.Name!);
    }

    private static MessageHubThreadSummary Summary(HubRow r, LastMessage? last, decimal? rating, DateTime now, string? supplierName = null)
    {
        var source = (MessageThreadSource)r.Source;
        var key = new MessageThreadKey(source, r.KeyId);
        var guestName = r.GuestName?.Trim();

        return new MessageHubThreadSummary(
            key,
            source,
            (MessageHubChannel)r.Channel,
            (MessageHubThreadKind)r.Kind,
            StateOf(r, now),
            r.PropertyId,
            r.PropertyName,
            r.PropertyId is null && source != MessageThreadSource.WhatsApp,
            r.BookingId,
            r.BookingCode is null ? null : BookingCodes.Format(r.BookingCode),
            string.IsNullOrEmpty(guestName) ? null : guestName,
            r.CheckInDate,
            r.CheckOutDate,
            r.LastMessageAt,
            last?.Origin,
            last?.Preview,
            r.UnreadCount,
            r.NeedsReply,
            rating,
            r.BusinessNumber,
            supplierName,
            last?.AttachmentKind,
            r.BookingSource == BookingSource.Direct ? BookingOrigins.Of(BookingSource.Direct, r.AttributionSource) : null);
    }

    private static MessageHubThreadState StateOf(HubRow row, DateTime now)
    {
        if ((MessageThreadSource)row.Source is MessageThreadSource.Storefront or MessageThreadSource.WhatsApp or MessageThreadSource.OtaReview or MessageThreadSource.Review)
            return MessageHubThreadState.Open;

        if ((MessageThreadSource)row.Source == MessageThreadSource.Ota)
            return row.IsArchived ? MessageHubThreadState.Archived : MessageHubThreadState.Open;

        if (row.BookingStatus is not { } status || row.CheckOutDate is not { } checkOut)
            return MessageHubThreadState.Closed;

        return GuestMessageRules.StateOf(BookingSource.Direct, (BookingStatus)status, checkOut, now) == GuestThreadState.Open
            ? MessageHubThreadState.Open
            : MessageHubThreadState.Closed;
    }

    private async Task<MessageThreadView> GetOtaThreadAsync(HostScope scope, MessageThreadKey key, bool includeAmounts, CancellationToken cancellationToken)
    {
        var thread = await db.OtaMessageThreads
            .AsNoTracking()
            .Where(t => t.OrgId == scope.OrgId && t.Id == key.Id)
            .InScope(scope)
            .Select(t => new
            {
                t.Id,
                t.PropertyId,
                PropertyName = t.Property != null ? t.Property.Name : null,
                t.BookingId,
                t.ChannelSource,
                t.Kind,
                t.OctorateAccommodationId,
                t.GuestDisplayName,
                t.UnreadCount,
                t.IsArchived,
                t.AnonymizedAt,
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw ThreadNotFound();
        var needsReply = await db.OtaMessageThreads
            .Where(t => t.OrgId == scope.OrgId && t.Id == key.Id)
            .AnyAsync(OtaThreadReplies.Waiting(db, OtaThreadReplies.OpenFrom(new DateTimeOffset(Now())), delivery ?? OutsideDelivery.Default), cancellationToken);

        var latest = await db.OtaMessages
            .AsNoTracking()
            .Where(m => m.OrgId == scope.OrgId && m.ThreadId == thread.Id)
            .OrderByDescending(m => m.SentAt)
            .ThenByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(GuestMessageRules.TranscriptMaxMessages + 1)
            .Select(m => new
            {
                m.Id,
                m.Direction,
                m.Origin,
                m.RuleCode,
                m.SenderName,
                m.Text,
                m.SentAt,
                m.ReadAt,
                m.DeliveryState,
                HasAttachment = m.AttachmentUrl != null,
                m.AttachmentContentType,
                m.TemplateId,
                m.AgentRunId,
                m.CreatedAt,
            })
            .ToListAsync(cancellationToken);
        var hasEarlier = latest.Count > GuestMessageRules.TranscriptMaxMessages;
        var templateNames = await Casazen.Infrastructure.Messages.Services.MessageTemplateUsage.NamesAsync(
            db, scope.OrgId, latest.Select(m => m.TemplateId), cancellationToken);
        var agents = await AgentsAsync(scope.OrgId, latest.Select(m => m.AgentRunId), cancellationToken);
        var messages = latest
            .Take(GuestMessageRules.TranscriptMaxMessages)
            .Reverse()
            .Select(m => new MessageHubMessage(
                m.Id,
                m.Direction,
                m.Origin,
                m.RuleCode,
                string.IsNullOrWhiteSpace(m.SenderName) ? null : m.SenderName,
                m.Text,
                m.SentAt,
                m.Direction == OtaMessageDirection.Inbound ? m.ReadAt : null,
                m.Direction == OtaMessageDirection.Outbound ? m.DeliveryState : null,
                m.HasAttachment ? m.AttachmentContentType : null,
                TemplateId: m.TemplateId is { } usedId && templateNames.ContainsKey(usedId) ? usedId : null,
                TemplateName: m.TemplateId is { } nameId ? templateNames.GetValueOrDefault(nameId) : null,
                Agent: AgentOf(agents, m.AgentRunId, m.CreatedAt)))
            .ToList();

        var card = await BookingCardAsync(scope, thread.BookingId, thread.PropertyId, thread.GuestDisplayName, includeAmounts, cancellationToken);
        var actions = await OtaActionsAsync(thread.ChannelSource, thread.Kind, thread.PropertyId, scope.OrgId, thread.OctorateAccommodationId, cancellationToken);

        return new MessageThreadView(
            key,
            MessageThreadSource.Ota,
            (MessageHubChannel)(int)thread.ChannelSource,
            (MessageHubThreadKind)(int)thread.Kind,
            thread.IsArchived ? MessageHubThreadState.Archived : MessageHubThreadState.Open,
            thread.PropertyId,
            thread.PropertyName,
            thread.PropertyId is null,
            thread.GuestDisplayName ?? card?.GuestName,
            thread.UnreadCount,
            needsReply,
            thread.AnonymizedAt is not null,
            card?.Card,
            card?.GuestId,
            actions,
            messages,
            hasEarlier);
    }

    /// <summary>
    /// What the host may do in a conversation of a channel (OCT-04): nothing while it has no property, or while its property is in a row of the
    /// mapping that nobody decided; nothing, with the reason <see cref="MessageThreadActions.ChatNotLicensedReason"/>, while the last pass of the copy found
    /// the chat of its listing not in the license (a reply would be refused: the reply box explains it, E23/F01/US01/T03); otherwise what
    /// <see cref="OtaChannelCapabilities"/> says for its channel and kind.
    /// </summary>
    private async Task<MessageThreadActions> OtaActionsAsync(
        OtaChannel channel,
        OtaThreadKind kind,
        Guid? propertyId,
        Guid orgId,
        string accommodationId,
        CancellationToken cancellationToken)
    {
        if (propertyId is not { } id || await channelMapping.IsWriteBlockedAsync(id, cancellationToken))
            return MessageThreadActions.Blocked(MessageThreadActions.MappingNotConfirmedReason);

        var notLicensed = await db.OtaMessageSyncStates
            .AsNoTracking()
            .AnyAsync(
                s => s.OrgId == orgId
                     && s.OctorateAccommodationId == accommodationId
                     && s.LastError == OtaMessageSyncErrorCodes.ChatNotLicensed,
                cancellationToken);
        if (notLicensed)
            return MessageThreadActions.Blocked(MessageThreadActions.ChatNotLicensedReason);

        return ActionsOf(OtaChannelCapabilities.For(channel, kind));
    }

    public async Task<IReadOnlyList<MessageChannelStatus>> GetChannelStatusAsync(HostScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var properties = db.Properties
            .AsNoTracking()
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope);
        var rows = await db.OctorateListingMappings
            .AsNoTracking()
            .Where(m => m.OrgId == scope.OrgId
                        && m.Status == OctorateMappingStatus.Confirmed
                        && m.PropertyId != null
                        && properties.Any(p => p.Id == m.PropertyId))
            .Select(m => new { PropertyId = m.PropertyId!.Value, m.OctorateAccommodationId })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return [];

        var propertyIds = rows.Select(r => r.PropertyId).Distinct().ToList();
        var names = await db.Properties
            .AsNoTracking()
            .Where(p => p.OrgId == scope.OrgId && propertyIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);
        var listings = rows
            .Where(r => names.ContainsKey(r.PropertyId))
            .Select(r => new { r.PropertyId, PropertyName = names[r.PropertyId], r.OctorateAccommodationId })
            .ToList();

        var accommodationIds = listings.Select(l => l.OctorateAccommodationId).Distinct().ToList();
        var states = (await db.OtaMessageSyncStates
                .AsNoTracking()
                .Where(s => s.OrgId == scope.OrgId && accommodationIds.Contains(s.OctorateAccommodationId))
                .Select(s => new { s.OctorateAccommodationId, s.LastError, s.UpdatedAt, s.LastRecentPassAt, s.LastDeepPassAt, s.InitialImportCompletedAt })
                .ToListAsync(cancellationToken))
            .ToDictionary(s => s.OctorateAccommodationId, StringComparer.Ordinal);

        return listings
            .OrderBy(l => l.PropertyName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(l => l.PropertyId)
            .Select(listing =>
            {
                if (!states.TryGetValue(listing.OctorateAccommodationId, out var state)
                    || (state.LastError is null && state.LastRecentPassAt is null && state.LastDeepPassAt is null && state.InitialImportCompletedAt is null))
                    return new MessageChannelStatus(listing.PropertyId, listing.PropertyName, MessageChannelStatuses.PendingSync, null);

                var status = state.LastError is null
                    ? MessageChannelStatuses.Available
                    : state.LastError == OtaMessageSyncErrorCodes.ChatNotLicensed
                        ? MessageChannelStatuses.WaitingPermission
                        : MessageChannelStatuses.Error;
                var checkedAt = state.LastError is null
                    ? new[] { state.LastRecentPassAt, state.LastDeepPassAt, state.InitialImportCompletedAt }.Max()
                    : state.UpdatedAt;
                return new MessageChannelStatus(listing.PropertyId, listing.PropertyName, status, checkedAt);
            })
            .ToList();
    }

    private static MessageThreadActions ActionsOf(OtaChannelCapability capability) =>
        new(capability.CanReply, capability.ContactDetailsAllowed, capability.AttachmentsConfirmed, capability.AutoReplyConfirmed, null);

    private async Task<MessageThreadView> GetDirectThreadAsync(HostScope scope, MessageThreadKey key, bool includeAmounts, CancellationToken cancellationToken)
    {
        var booking = await DirectBookingAsync(scope, key.Id, cancellationToken);
        var view = await guestMessages.GetForHostAsync(key.Id, cancellationToken);
        if (view.State == GuestThreadState.Unavailable)
            throw ThreadNotFound();

        var card = await BookingCardAsync(scope, key.Id, booking.PropertyId, null, includeAmounts, cancellationToken);
        var open = view.State == GuestThreadState.Open;
        var actions = open
            ? ActionsOf(OtaChannelCapabilities.Direct)
            : MessageThreadActions.Blocked(MessageThreadActions.ThreadClosedReason);
        var messageIds = view.Messages.Select(m => m.Id).ToList();
        var stored = await db.GuestMessages.AsNoTracking()
            .Where(m => m.OrgId == scope.OrgId && messageIds.Contains(m.Id))
            .Select(m => new { m.Id, m.Origin, m.TemplateId, m.AgentRunId, m.CreatedAt })
            .ToDictionaryAsync(m => m.Id, cancellationToken);
        var directTemplates = await Casazen.Infrastructure.Messages.Services.MessageTemplateUsage.NamesAsync(
            db, scope.OrgId, stored.Values.Select(m => m.TemplateId), cancellationToken);
        var agents = await AgentsAsync(scope.OrgId, stored.Values.Select(m => m.AgentRunId), cancellationToken);
        var messages = view.Messages
            .Select(m =>
            {
                var row = stored.GetValueOrDefault(m.Id);
                var templateName = row?.TemplateId is { } id ? directTemplates.GetValueOrDefault(id) : null;
                return new MessageHubMessage(
                    m.Id,
                    m.Sender == GuestMessageSender.Guest ? OtaMessageDirection.Inbound : OtaMessageDirection.Outbound,
                    m.Sender == GuestMessageSender.Guest ? MessageOrigin.Guest : row?.Origin ?? MessageOrigin.Person,
                    null,
                    null,
                    m.Text,
                    m.CreatedAt,
                    null,
                    null,
                    null,
                    TemplateId: templateName is null ? null : row!.TemplateId,
                    TemplateName: templateName,
                    Agent: row is null ? null : AgentOf(agents, row.AgentRunId, row.CreatedAt));
            })
            .ToList();

        return new MessageThreadView(
            key,
            MessageThreadSource.Direct,
            MessageHubChannel.Direct,
            MessageHubThreadKind.Reservation,
            open ? MessageHubThreadState.Open : MessageHubThreadState.Closed,
            booking.PropertyId,
            booking.PropertyName,
            false,
            card?.GuestName,
            view.UnreadCount,
            view.NeedsReply,
            false,
            card?.Card,
            card?.GuestId,
            actions,
            messages,
            false);
    }

    private Task<AgentRunNames> AgentsAsync(Guid orgId, IEnumerable<Guid?> runIds, CancellationToken cancellationToken) =>
        flags?.IsEnabled(FeatureFlags.AgentEngine) == true
            ? AgentRunNames.ReadAsync(db, orgId, runIds, withAgents: true, cancellationToken)
            : Task.FromResult(AgentRunNames.None);

    private static MessageHubAgent? AgentOf(AgentRunNames names, Guid? runId, DateTime writtenAt) =>
        runId is { } id && names.AgentAt(id, writtenAt) is { } name ? new MessageHubAgent(name, id) : null;

    private async Task<DirectBooking> DirectBookingAsync(HostScope scope, Guid bookingId, CancellationToken cancellationToken)
    {
        var booking = await db.Bookings
            .AsNoTracking()
            .Where(b => b.OrgId == scope.OrgId && b.Id == bookingId)
            .InScope(scope)
            .Select(b => new DirectBooking(b.PropertyId, b.Property.Name))
            .FirstOrDefaultAsync(cancellationToken);
        return booking ?? throw ThreadNotFound();
    }

    /// <summary>
    /// The booking card and the guest of the booking. A booking of another property than the thread's is not shown (a thread is never shown under a
    /// property it was not mapped to, and a stray link must not show a stay at a house the caller may not reach); one of another org is not found.
    /// The money is read only for a caller who may read payments.
    /// </summary>
    private async Task<BookingCardResult?> BookingCardAsync(
        HostScope scope,
        Guid? bookingId,
        Guid? threadPropertyId,
        string? threadGuestName,
        bool includeAmounts,
        CancellationToken cancellationToken)
    {
        if (bookingId is not { } id)
            return null;

        var booking = await db.Bookings
            .AsNoTracking()
            .Where(b => b.OrgId == scope.OrgId && b.Id == id)
            .Select(b => new
            {
                b.Id,
                b.BookingCode,
                b.GuestId,
                GuestFirstName = b.Guest.FirstName,
                GuestLastName = b.Guest.LastName,
                b.PropertyId,
                b.Property.Currency,
                b.CheckInDate,
                b.CheckOutDate,
                b.NumberOfGuests,
                b.NumberOfAdults,
                b.NumberOfChildren,
                b.Status,
                b.Source,
                b.AttributionSource,
                b.ChannelLabel,
                b.OctorateReservationId,
                b.TotalPrice,
                b.OtaCommission,
                b.OtaNetAmount,
                b.OtaPaidAmount,
                b.OtaBalanceAmount,
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (booking is null || (threadPropertyId is { } propertyId && booking.PropertyId != propertyId))
            return null;

        MessageBookingAmounts? amounts = null;
        if (includeAmounts)
        {
            // Whose money the booking has is the one rule of NF-77 (BookingAmountSourceRules): a booking of a channel, or a reservation of the booking
            // engine of the agency that the import made, has the figures of the channel manager; a booking CasaZen made and sent to Octorate has a
            // reservation there too (OctorateReservationId), but its money is CasaZen's, and only the row of the mirror tells the two apart.
            var facts = new Booking { Source = booking.Source, OctorateReservationId = booking.OctorateReservationId };
            var pushedByCasaZen = !string.IsNullOrWhiteSpace(booking.OctorateReservationId)
                && await db.OctorateBookingSyncs
                    .AsNoTracking()
                    .AnyAsync(s => s.OrgId == scope.OrgId && s.BookingId == id, cancellationToken);
            if (BookingAmountSourceRules.HoldsChannelManagerMoney(facts, pushedByCasaZen))
            {
                amounts = new MessageBookingAmounts(
                    booking.TotalPrice > 0m ? booking.TotalPrice : null,
                    booking.OtaPaidAmount,
                    booking.OtaCommission,
                    booking.OtaNetAmount,
                    booking.OtaBalanceAmount);
            }
            else
            {
                var payments = await db.Payments
                    .AsNoTracking()
                    .Where(p => p.OrgId == scope.OrgId && p.BookingId == id)
                    .Select(p => new BookingPaymentFact(p.Status, p.Amount, p.RefundedAmount))
                    .ToListAsync(cancellationToken);
                amounts = new MessageBookingAmounts(booking.TotalPrice, BookingListRules.PaidAmount(payments), null, null, null);
            }
        }

        var name = $"{booking.GuestFirstName} {booking.GuestLastName}".Trim();
        var card = new MessageBookingCard(
            booking.Id,
            BookingCodes.Format(booking.BookingCode),
            name.Length > 0 ? name : threadGuestName ?? string.Empty,
            booking.CheckInDate,
            booking.CheckOutDate,
            booking.NumberOfGuests,
            booking.NumberOfAdults,
            booking.NumberOfChildren,
            booking.Status,
            booking.Source,
            booking.ChannelLabel,
            StayCurrency.Normalize(booking.Currency),
            amounts,
            BookingOrigins.Of(booking.Source, booking.AttributionSource));
        return new BookingCardResult(card, booking.GuestId, name.Length > 0 ? name : null);
    }

    private static NotFoundException ThreadNotFound() =>
        new("The message thread was not found or is not within reach") { Code = ThreadNotFoundCode, MessageKey = "MessageThreadNotFound" };

    private static NotFoundException MessageNotFound() =>
        new("The message was not found or is not within reach") { Code = MessageNotFoundCode, MessageKey = "MessageNotFound" };

    private static NotFoundException AttachmentUnavailable() =>
        new("The attachment is no longer available") { Code = AttachmentUnavailableCode, MessageKey = "AttachmentUnavailable" };

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    private sealed record DirectBooking(Guid PropertyId, string PropertyName);

    private sealed record BookingCardResult(MessageBookingCard Card, Guid GuestId, string? GuestName);

    private sealed record LastMessage(MessageOrigin Origin, string? Preview, string? AttachmentKind = null);

    private sealed class HubRow
    {
        public int Source { get; set; }

        public Guid KeyId { get; set; }

        public string? BusinessNumber { get; set; }
        public int Channel { get; set; }

        public int Kind { get; set; }

        public Guid? PropertyId { get; set; }

        public string? PropertyName { get; set; }

        public Guid? BookingId { get; set; }

        public BookingSource? BookingSource { get; set; }
        public string? AttributionSource { get; set; }
        public string? BookingCode { get; set; }

        public string? GuestName { get; set; }

        public DateTime? CheckInDate { get; set; }

        public DateTime? CheckOutDate { get; set; }

        public int? BookingStatus { get; set; }

        public bool IsArchived { get; set; }

        public DateTime LastMessageAt { get; set; }

        public int UnreadCount { get; set; }

        public bool NeedsReply { get; set; }
    }
}
