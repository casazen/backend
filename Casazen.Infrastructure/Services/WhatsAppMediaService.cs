using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed class WhatsAppMediaService(AppDbContext db, WhatsAppNumberDirectory numbers, WhatsAppMediaClient client,
    IFileStorage storage, ILogger<WhatsAppMediaService> logger)
{
    private sealed record Target(Guid Id, Guid OrgId, Guid ThreadId, string PhoneNumberId, string MediaId, string MediaKind,
        string? MediaMimeType, string? MediaFileName, string? MediaStorageKey);

    // Meta deletes the media of a message after a while: the file is copied to the private bucket as soon as it arrives, so it stays readable.
    public async Task<WhatsAppMediaOutcome> StoreAsync(Guid messageId, CancellationToken ct)
    {
        var target = await TargetAsync(db.WhatsAppMessages.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(m => m.Id == messageId), ct);
        if (target is null)
            return WhatsAppMediaOutcome.Gone;
        if (target.MediaStorageKey is not null)
            return WhatsAppMediaOutcome.Downloaded;
        return await CopyAsync(target, ct);
    }

    public async Task<WhatsAppMediaFile> OpenAsync(HostScope scope, Guid threadId, Guid messageId, CancellationToken ct)
    {
        var thread = WhatsAppChatService.InHostScope(db, scope).Where(t => t.Id == threadId);
        var target = await TargetAsync(db.WhatsAppMessages.Where(m => m.OrgId == scope.OrgId && m.Id == messageId && m.ThreadId == threadId
            && thread.Any()), ct) ?? throw Unavailable("message_not_found");

        if (target.MediaStorageKey is null)
        {
            var outcome = await CopyAsync(target, ct);
            if (outcome != WhatsAppMediaOutcome.Downloaded)
                throw Unavailable("attachment_unavailable");
            target = target with { MediaStorageKey = WhatsAppMediaRules.StorageKey(target.OrgId, target.ThreadId, target.Id) };
        }

        var stream = await storage.OpenReadAsync(StorageBucket.Private, target.MediaStorageKey!, ct) ?? throw Unavailable("attachment_unavailable");
        var contentType = WhatsAppMediaRules.ContentTypeOf(target.MediaMimeType);
        return new WhatsAppMediaFile(stream, contentType,
            target.MediaFileName ?? WhatsAppMediaRules.DefaultFileName(target.MediaKind, contentType), WhatsAppMediaRules.IsDisplayable(contentType));
    }

    private async Task<Target?> TargetAsync(IQueryable<WhatsAppMessage> messages, CancellationToken ct) =>
        await messages.Where(m => m.MediaId != null && m.MediaKind != null)
            .Join(db.WhatsAppThreads.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]), m => m.ThreadId, t => t.Id,
                (m, t) => new Target(m.Id, m.OrgId, m.ThreadId, t.PhoneNumberId, m.MediaId!, m.MediaKind!, m.MediaMimeType, m.MediaFileName, m.MediaStorageKey))
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);

    private async Task<WhatsAppMediaOutcome> CopyAsync(Target target, CancellationToken ct)
    {
        if (await numbers.ResolveAsync(target.PhoneNumberId, ct) is not { } number || number.OrgId != target.OrgId)
            return WhatsAppMediaOutcome.Unavailable;

        var (outcome, media) = await client.DownloadAsync(target.PhoneNumberId, number, target.MediaId, ct);
        if (outcome != WhatsAppMediaOutcome.Downloaded || media is null)
        {
            logger.LogInformation("WhatsApp media of message {MessageId}: not copied ({Outcome})", target.Id, outcome);
            return outcome;
        }

        var key = WhatsAppMediaRules.StorageKey(target.OrgId, target.ThreadId, target.Id);
        using (var content = new MemoryStream(media.Content, writable: false))
            await storage.PutAsync(StorageBucket.Private, key, content, media.ContentType, ct);

        // A second copy of the same message (the job and a host who opened it first) writes the same key and the same row.
        await db.WhatsAppMessages.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(m => m.Id == target.Id && m.OrgId == target.OrgId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.MediaStorageKey, key)
                .SetProperty(m => m.MediaMimeType, m => m.MediaMimeType ?? media.ContentType), ct);
        logger.LogInformation("WhatsApp media of message {MessageId}: copied to private storage", target.Id);
        return WhatsAppMediaOutcome.Downloaded;
    }

    private static NotFoundException Unavailable(string code) => new("The file of the message is not available.") { Code = code };
}
