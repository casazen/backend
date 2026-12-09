using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class WhatsAppChatService(AppDbContext db, WhatsAppNumberDirectory numbers, ICrmContactIndex index,
    WhatsAppTextClient client, TimeProvider clock)
{
    internal static IQueryable<WhatsAppThread> InHostScope(AppDbContext db, HostScope scope) =>
        db.WhatsAppThreads.Where(t => t.OrgId == scope.OrgId && scope.GrantedToUserId == null);

    private IQueryable<WhatsAppThread> ForNumber(string numberId, WhatsAppHubNumber number) =>
        db.WhatsAppThreads.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(t => t.OrgId == number.OrgId && t.PhoneNumberId == numberId);

    private IQueryable<WhatsAppMessage> Messages(WhatsAppThread thread) =>
        db.WhatsAppMessages.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(m => m.OrgId == thread.OrgId && m.ThreadId == thread.Id);

    public async Task<Guid?> ReceiveAsync(string numberId, string recipient, string? name, string providerId, string text, DateTime timestamp, OtaMessageDirection direction, OtaMessageDeliveryState? delivery, CancellationToken ct, bool alreadyRead = false, WhatsAppMedia? media = null)
    {
        if (await numbers.ResolveAsync(numberId, ct) is not { } number)
            return null;

        // A webhook batch can contain several independently locked events for the same conversation.
        db.ChangeTracker.Clear();
        var contact = index.Hash($"wa:{number.OrgId:N}:{numberId}:{recipient}");
        var messageKey = ProviderKey(providerId);
        await using var transaction = await LockAsync(contact, ct);
        var thread = await FindOrCreateAsync(numberId, number, contact, recipient, name, ct);
        if (db.Entry(thread).State != EntityState.Added)
        {
            var existing = await Messages(thread).SingleOrDefaultAsync(m => m.Direction == direction && m.ProviderKey == messageKey, ct);
            if (existing is not null)
            {
                if (direction == OtaMessageDirection.Outbound)
                {
                    // A delivery notification can arrive before the echo that contains the actual message.
                    if (text.Length > 0)
                        existing.Text = text;
                    if (delivery == OtaMessageDeliveryState.Error)
                        existing.DeliveryState = delivery;
                    var gainedMedia = media is not null && existing.MediaId is null;
                    if (gainedMedia)
                        SetMedia(existing, media!);
                    await db.SaveChangesAsync(ct);
                    await RefreshNeedsReplyAsync(thread, ct);
                    await db.SaveChangesAsync(ct);
                    if (transaction is not null)
                        await transaction.CommitAsync(ct);
                    return gainedMedia ? existing.Id : null;
                }
                return null;
            }
        }

        if (name is { Length: > 0 and <= 100 })
            thread.DisplayName = name;

        var message = new WhatsAppMessage
        {
            Id = Guid.NewGuid(),
            OrgId = thread.OrgId,
            ThreadId = thread.Id,
            Direction = direction,
            DeliveryState = delivery,
            SentAt = timestamp,
            ReadAt = alreadyRead ? timestamp : null,
            Text = text,
            IdempotencyKey = messageKey,
            ProviderKey = messageKey,
        };
        if (media is not null)
            SetMedia(message, media);
        db.WhatsAppMessages.Add(message);
        if (direction == OtaMessageDirection.Inbound)
        {
            if (!alreadyRead) thread.UnreadCount++;
            if (timestamp > thread.LastInboundAt)
                thread.LastInboundAt = timestamp;
        }
        if (timestamp > thread.LastMessageAt)
            thread.LastMessageAt = timestamp;
        await db.SaveChangesAsync(ct);
        await RefreshNeedsReplyAsync(thread, ct);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return media is null ? null : message.Id;
    }

    private static void SetMedia(WhatsAppMessage message, WhatsAppMedia media)
    {
        message.MediaId = media.Id;
        message.MediaKind = media.Kind;
        message.MediaMimeType = media.MimeType is null ? null : WhatsAppMediaRules.ContentTypeOf(media.MimeType);
        message.MediaFileName = WhatsAppMediaRules.CleanFileName(media.FileName);
    }

    internal async Task<MessageThreadView> GetForHostAsync(HostScope scope, MessageThreadKey key, CancellationToken ct)
    {
        var thread = await InHostScope(db, scope).AsNoTracking().SingleOrDefaultAsync(t => t.Id == key.Id, ct)
            ?? throw NotFound();
        var recent = await Messages(thread).AsNoTracking().OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id)
            .Take(GuestMessageRules.TranscriptMaxMessages + 1).ToListAsync(ct);
        var reason = BlockedReason(thread, await numbers.ResolveAsync(thread.PhoneNumberId, ct));
        return new MessageThreadView(key, MessageThreadSource.WhatsApp, MessageHubChannel.WhatsApp, MessageHubThreadKind.Request,
            MessageHubThreadState.Open, null, null, false, thread.DisplayName, thread.UnreadCount, thread.NeedsReply,
            false, null, null, reason is null ? new(true, true, false, false, null) : MessageThreadActions.Blocked(reason),
            recent.Take(GuestMessageRules.TranscriptMaxMessages).Reverse().Select(ToHub).ToList(), recent.Count > GuestMessageRules.TranscriptMaxMessages, BusinessNumber: thread.BusinessNumber, ContactNumber: "+" + thread.Recipient);
    }

    public async Task<IReadOnlyList<MessageHubMessage>> EarlierAsync(HostScope scope, Guid threadId, Guid before, CancellationToken ct)
    {
        var thread = await InHostScope(db, scope).AsNoTracking().SingleOrDefaultAsync(t => t.Id == threadId, ct) ?? throw NotFound();
        var rows = Messages(thread).AsNoTracking();
        var cursor = await rows.Where(m => m.Id == before).Select(m => (DateTime?)m.SentAt).SingleOrDefaultAsync(ct) ?? throw NotFound();
        var page = await rows.Where(m => m.SentAt < cursor || (m.SentAt == cursor && m.Id.CompareTo(before) < 0))
            .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(GuestMessageRules.TranscriptMaxMessages).ToListAsync(ct);
        page.Reverse();
        return page.Select(ToHub).ToList();
    }

    private string? BlockedReason(WhatsAppThread thread, WhatsAppHubNumber? number)
    {
        if (number?.OrgId != thread.OrgId)
            return "whatsapp_disconnected";
        return thread.LastInboundAt <= Now().AddHours(-24) ? "whatsapp_window_closed" : null;
    }

    internal async Task<MessageHubReadResult> MarkReadAsync(HostScope scope, MessageThreadKey key, CancellationToken ct)
    {
        var contact = await HostContactAsync(scope, key, ct);
        await using var transaction = await LockAsync(contact, ct);
        var thread = await InHostScope(db, scope).SingleAsync(t => t.Id == key.Id, ct);
        var unread = await Messages(thread).Where(m => m.Direction == OtaMessageDirection.Inbound && m.ReadAt == null).ToListAsync(ct);
        foreach (var m in unread)
            m.ReadAt = Now();
        thread.UnreadCount = 0;
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return new MessageHubReadResult(key, 0);
    }

    internal async Task<MessageReplyResult> ReplyAsync(HostScope scope, MessageThreadKey key, string? idempotencyKey, string? text, CancellationToken ct)
    {
        var contact = await HostContactAsync(scope, key, ct);
        var body = GuestMessageRules.NormalizeText(text);
        if (body is null || body.Length > GuestMessageRules.TextMaxLength)
            throw new DomainRuleException(MessageChannelRules.TextInvalidCode, "GuestMessageTextInvalid");
        return await SendAsync(contact, idempotencyKey, body, false,
            () => InHostScope(db, scope).SingleAsync(t => t.Id == key.Id, ct), ct);
    }

    public async Task<MessageReplyResult> StartAsync(HostScope scope, string numberId, string phone, string? idempotencyKey, CancellationToken ct)
    {
        if (scope.GrantedToUserId != null || await numbers.ResolveAsync(numberId, ct) is not { } number
            || number.OrgId != scope.OrgId || string.IsNullOrWhiteSpace(number.OpeningTemplate) || string.IsNullOrWhiteSpace(number.OpeningText))
            throw NotFound();
        if (phone.Length is < 6 or > 16 || phone[0] != '+' || phone[1] == '0' || !phone[1..].All(char.IsAsciiDigit))
            throw new ValidationException("Use an international phone number with a leading +.");
        var recipient = phone[1..];
        var contact = index.Hash($"wa:{number.OrgId:N}:{numberId}:{recipient}");
        return await SendAsync(contact, idempotencyKey, number.OpeningText, true,
            () => FindOrCreateAsync(numberId, number, contact, recipient, null, ct), ct);
    }

    private async Task<WhatsAppThread> FindOrCreateAsync(string numberId, WhatsAppHubNumber number, string contact, string recipient, string? name, CancellationToken ct)
    {
        var thread = await ForNumber(numberId, number).SingleOrDefaultAsync(t => t.ContactHash == contact, ct);
        if (thread is not null) return thread;

        thread = new WhatsAppThread
        {
            Id = Guid.NewGuid(),
            OrgId = number.OrgId,
            BusinessNumber = number.DisplayNumber,
            PhoneNumberId = numberId,
            ContactHash = contact,
            Recipient = recipient,
            DisplayName = name is { Length: > 0 and <= 100 } ? name : $"•••{recipient[^4..]}",
        };
        db.WhatsAppThreads.Add(thread);
        return thread;
    }

    private async Task<MessageReplyResult> SendAsync(string contact, string? idempotencyKey, string body, bool template,
        Func<Task<WhatsAppThread>> resolveThread, CancellationToken ct)
    {
        var messageKey = GuestMessageRules.NormalizeIdempotencyKey(idempotencyKey)
            ?? throw new DomainRuleException("idempotency_key_invalid", "IdempotencyKeyInvalid");

        WhatsAppThread thread;
        WhatsAppMessage message;
        WhatsAppHubNumber number;
        MessageThreadKey key;
        await using (var transaction = await LockAsync(contact, ct))
        {
            thread = await resolveThread();
            key = new MessageThreadKey(MessageThreadSource.WhatsApp, thread.Id);
            var existing = await Messages(thread).SingleOrDefaultAsync(m => m.Direction == OtaMessageDirection.Outbound && m.IdempotencyKey == messageKey, ct);
            if (existing is not null)
                return Result(key, existing, true);
            number = await numbers.ResolveAsync(thread.PhoneNumberId, ct) ?? throw new DomainConflictException("whatsapp_disconnected", "GuestThreadClosed");
            if (number.OrgId != thread.OrgId) throw NotFound();
            if (template) body = number.OpeningText;
            if (!template && BlockedReason(thread, number) is { } reason)
                throw new DomainConflictException(reason, "GuestThreadClosed");

            // Commit the key before sending. If the worker stops after Meta accepts the POST, a retry must never send it twice.
            message = new WhatsAppMessage
            {
                Id = Guid.NewGuid(),
                ThreadId = thread.Id,
                OrgId = thread.OrgId,
                Text = body,
                SentAt = Now(),
                Direction = OtaMessageDirection.Outbound,
                DeliveryState = OtaMessageDeliveryState.ManualVerify,
                IdempotencyKey = messageKey,
            };
            db.Add(message);
            thread.LastMessageAt = message.SentAt;
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }

        var receipt = await client.SendAsync(thread.PhoneNumberId, number, thread.Recipient, message.Id, body, template, ct);
        await UpdateDeliveryAsync(thread.PhoneNumberId, message.Id, receipt.State, false, CancellationToken.None, receipt.ProviderId);
        return Result(key, message, false);
    }

    public async Task UpdateDeliveryAsync(string numberId, Guid messageId, OtaMessageDeliveryState state, bool fromWebhook, CancellationToken ct, string? providerId = null)
    {
        if (await numbers.ResolveAsync(numberId, ct) is not { } number)
            return;
        var threads = ForNumber(numberId, number);
        var contact = await threads.Where(t => t.Messages.Any(m => m.Id == messageId && m.OrgId == number.OrgId))
            .Select(t => t.ContactHash).SingleOrDefaultAsync(ct);
        if (contact is null)
            return;

        await using var transaction = await LockAsync(contact, ct);
        var thread = await threads.SingleAsync(t => t.ContactHash == contact, ct);
        var message = await Messages(thread).SingleAsync(m => m.Id == messageId && m.Direction == OtaMessageDirection.Outbound, ct);
        // The request context can still track the pre-send rows while a callback has already committed on another replica.
        await db.Entry(thread).ReloadAsync(ct);
        await db.Entry(message).ReloadAsync(ct);
        if (providerId is { Length: > 0 } && message.ProviderKey is null)
        {
            var providerKey = ProviderKey(providerId);
            // A status-only notification or app echo can reach the webhook before the HTTP send returns.
            var echo = await Messages(thread).SingleOrDefaultAsync(m => m.Direction == OtaMessageDirection.Outbound
                && m.Id != message.Id && m.ProviderKey == providerKey, ct);
            if (echo is not null)
            {
                if (echo.DeliveryState == OtaMessageDeliveryState.Error)
                    state = OtaMessageDeliveryState.Error;
                db.Remove(echo);
                await db.SaveChangesAsync(ct);
            }
            message.ProviderKey = providerKey;
            await db.SaveChangesAsync(ct);
        }
        if (message.DeliveryState == OtaMessageDeliveryState.ManualVerify || (fromWebhook && state == OtaMessageDeliveryState.Error))
        {
            message.DeliveryState = state;
            await db.SaveChangesAsync(ct);
            await RefreshNeedsReplyAsync(thread, ct);
            await db.SaveChangesAsync(ct);
        }
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    private async Task RefreshNeedsReplyAsync(WhatsAppThread thread, CancellationToken ct) =>
        thread.NeedsReply = thread.LastInboundAt != default && !await Messages(thread).AnyAsync(m => m.Direction == OtaMessageDirection.Outbound
            && m.DeliveryState == OtaMessageDeliveryState.Sent && m.SentAt >= thread.LastInboundAt, ct);

    private async Task<string> HostContactAsync(HostScope scope, MessageThreadKey key, CancellationToken ct) =>
        await InHostScope(db, scope).Where(t => t.Id == key.Id).Select(t => t.ContactHash).SingleOrDefaultAsync(ct) ?? throw NotFound();

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAsync(string contact, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.WhatsAppChat, contact));

    private static string ProviderKey(string providerId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerId)));

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
    private static NotFoundException NotFound() => new("Conversation not found.") { Code = "thread_not_found" };
    private static MessageHubMessage ToHub(WhatsAppMessage m) =>
        new(m.Id, m.Direction, m.Direction == OtaMessageDirection.Inbound ? MessageOrigin.Guest : MessageOrigin.Person,
            null, null, m.Text, m.SentAt, m.ReadAt, m.DeliveryState,
            m.MediaKind is null ? null : WhatsAppMediaRules.ContentTypeOf(m.MediaMimeType),
            m.MediaKind is null ? null : m.MediaFileName ?? WhatsAppMediaRules.DefaultFileName(m.MediaKind, WhatsAppMediaRules.ContentTypeOf(m.MediaMimeType)),
            m.MediaKind);

    private static MessageReplyResult Result(MessageThreadKey key, WhatsAppMessage m, bool replayed) =>
        new(MessageContactChannel.WhatsApp, key, ToHub(m), m.DeliveryState!.Value, replayed,
            m.DeliveryState == OtaMessageDeliveryState.Error ? "whatsapp_send_failed" : null);
}
