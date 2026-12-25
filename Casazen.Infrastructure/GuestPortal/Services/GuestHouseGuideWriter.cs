using Casazen.Core.GuestPortal;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal.Services;

public sealed class GuestHouseGuideWriter(AppDbContext db, GuestHouseGuideStorage guides, IGuestGuideTranslationQueue translations) : IGuestHouseGuideWriter
{
    public async Task<GuestHouseGuide?> ReadAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        var row = await db.Properties.AsNoTracking().Where(property => property.Id == propertyId && property.OrgId == orgId).Select(property => new { property.GuestHouseGuideJson }).SingleOrDefaultAsync(ct);
        return row is null ? null : guides.Read(propertyId, row.GuestHouseGuideJson);
    }

    public async Task<bool> SaveTextAsync(Guid orgId, Guid propertyId, Func<GuestHouseGuide, GuestHouseGuide> change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        var house = db.Properties.Where(property => property.Id == propertyId && property.OrgId == orgId);
        var stored = await house.Select(property => property.GuestHouseGuideJson).SingleAsync(ct);
        var previous = guides.Read(propertyId, stored);
        var next = change(previous);
        var json = guides.Protect(propertyId, next with { Content = previous.ContentAfterPlainTextEdit(next), Translations = null, EditVersion = null });

        // The words of two people who write at the same time are never mixed: the second one starts again from what it finds.
        if (await house.Where(property => property.GuestHouseGuideJson == stored).ExecuteUpdateAsync(set => set.SetProperty(property => property.GuestHouseGuideJson, json), ct) == 0)
            return false;

        translations.Queue(orgId, propertyId);
        return true;
    }
}
