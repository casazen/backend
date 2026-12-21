using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.CheckIn.Services;

// Writes one text to the guest of a booking on every conversation that reaches them: the channel's chat or the direct one, and the
// WhatsApp conversations linked to the booking (only inside Meta's 24-hour window: outside it the reply service refuses). Each channel
// is tried on its own, so a channel down never stops the others. With an author the text is the person's own, as if written in Messages.
public sealed class GuestChatDelivery(AppDbContext db, IMessageReplyService messages, IFeatureFlags flags, ILogger<GuestChatDelivery> logger)
{
    public const string Email = "email";

    public const string Chat = "chat";

    public const string WhatsApp = "whatsapp";

    public async Task<IReadOnlyList<string>> SendAsync(Guid orgId, Guid bookingId, string text, string idempotencyKey, CancellationToken ct, string? authorUserId = null)
    {
        var scope = new HostScope(orgId);
        var origin = authorUserId is null ? MessageOrigin.Automation : MessageOrigin.Person;
        var sent = new List<string>();

        try
        {
            var contact = await messages.ChooseChannelAsync(scope, bookingId, ct);
            var thread = contact.ThreadKey;
            if (thread is null && flags.IsEnabled(FeatureFlags.GuestPortal))
                thread = MessageThreadKey.ForDirect(bookingId);

            if (thread is { } chatThread
                && (await messages.ReplyAsync(scope, chatThread, text, $"{idempotencyKey}:chat", authorUserId, origin, null, ct)).State == OtaMessageDeliveryState.Sent)
                sent.Add(Chat);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Chat message for booking {BookingId} not sent ({ErrorType})", bookingId, ex.GetType().Name);
        }

        if (!flags.IsEnabled(FeatureFlags.WhatsAppHub))
            return sent;

        var threads = await db.WhatsAppThreadLinks.AsNoTracking()
            .Where(l => l.OrgId == orgId && l.BookingId == bookingId)
            .Select(l => l.ThreadId)
            .Distinct()
            .ToListAsync(ct);
        foreach (var threadId in threads)
        {
            try
            {
                var result = await messages.ReplyAsync(
                    scope, new MessageThreadKey(MessageThreadSource.WhatsApp, threadId), text, $"{idempotencyKey}:wa:{threadId:N}", authorUserId, origin, null, ct);
                if (result.State == OtaMessageDeliveryState.Sent && !sent.Contains(WhatsApp))
                    sent.Add(WhatsApp);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation("WhatsApp message for booking {BookingId} not sent ({ErrorType})", bookingId, ex.GetType().Name);
            }
        }

        return sent;
    }
}
