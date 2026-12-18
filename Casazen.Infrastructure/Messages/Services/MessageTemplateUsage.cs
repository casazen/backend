using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Messages.Services;

public static class MessageTemplateUsage
{
    // A template of another org is ignored, never an error: the message is sent anyway and only the link is lost.
    public static async Task<MessageHubMessage?> RecordAsync(
        AppDbContext db, Guid orgId, MessageReplyResult result, Guid? templateId, CancellationToken ct)
    {
        if (templateId is not { } id || result.Message is not { } message || result.Replayed)
            return result.Message;

        var name = await db.MessageTemplates.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(t => t.Id == id && t.OrgId == orgId)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(ct);
        if (name is null)
            return message;

        var updated = result.Channel switch
        {
            MessageContactChannel.Ota => await db.OtaMessages.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .Where(m => m.Id == message.Id && m.OrgId == orgId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.TemplateId, id), ct),
            MessageContactChannel.Direct => await db.GuestMessages.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .Where(m => m.Id == message.Id && m.OrgId == orgId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.TemplateId, id), ct),
            _ => 0,
        };
        return updated == 0 ? message : message with { TemplateId = id, TemplateName = name };
    }

    public static async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(
        AppDbContext db, Guid orgId, IEnumerable<Guid?> templateIds, CancellationToken ct)
    {
        var ids = templateIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();
        return await db.MessageTemplates.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(t => t.OrgId == orgId && ids.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Name, ct);
    }
}
