using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Casazen.Infrastructure.Services;

public sealed record SeoAction(Guid ActionId, string Event, string Path, string Source);

public sealed class SeoActions(AppDbContext db, ISeoComuneCatalog directory, IOptions<SeoEventOptions> settings, TimeProvider clock)
{
    private static bool IsManual(string path) => path is "/guida/canali-channel-manager.html" or "/guida/ospiti-checkin.html"
        or "/guida/alloggiati-istat.html" or "/guida/imposta-soggiorno-documenti.html" or "/guida/sito-prenotazione.html";

    public static SeoEventType? Parse(SeoAction input)
    {
        if (input.ActionId == Guid.Empty || input.Path is not { Length: > 0 and <= 100 } || input.Path.IndexOfAny(['?', '#', '@']) >= 0 ||
            input.Source is not ("google" or "bing" or "assistant" or "other" or "unknown")) return null;
        return input.Event switch
        {
            "guide_to_pms" when IsManual(input.Path) || input.Path.StartsWith("/p/", StringComparison.Ordinal) => SeoEventType.GuideToPms,
            "demo_start" => SeoEventType.DemoStart,
            "invite_click" => SeoEventType.InviteClick,
            _ => null,
        };
    }

    public async Task<bool> RecordAsync(SeoAction action, CancellationToken ct)
    {
        var type = Parse(action);
        if (type == null) return false;
        string code = "";
        string group = "product";
        if (IsManual(action.Path)) group = "guide";
        else if (action.Path == SeoPagePaths.Hub) group = "hub";
        else if (action.Path.StartsWith("/p/", StringComparison.Ordinal))
        {
            var slug = action.Path.Split('/')[^1];
            var town = await directory.GetPilotBySlugAsync(slug, ct);
            if (town == null) return false;
            var kind = action.Path.StartsWith("/p/tassa-soggiorno/", StringComparison.Ordinal)
                ? SeoPageType.TouristTaxCalc : SeoPageType.ComplianceGuide;
            if (action.Path != SeoPagePaths.For(town, kind)) return false;
            code = town.Code;
            if (!await db.SeoContentPages.AnyAsync(p => p.ComuneCode == code && p.PageType == kind && p.PublishedRevisionId != null, ct))
                return false;
            group = kind == SeoPageType.TouristTaxCalc ? "tax" : "guide";
        }
        else if (action.Path is not ("/" or "/affitti-brevi" or "/affitti-lunghi" or "/channel-manager-case-vacanze"
            or "/pms-ai" or "/per-i-fornitori" or "/funzionalita" or "/chi-siamo")) return false;

        // Separate event types use only controlled campaign dimensions. The random key identifies one action, never a visit.
        var row = new SeoEvent
        {
            Id = action.ActionId,
            Event = type.Value,
            ComuneCode = code,
            UtmSource = action.Source,
            UtmMedium = group,
            UtmCampaign = action.Path,
            OccurredAt = clock.GetUtcNow().UtcDateTime,
        };
        if (await db.SeoEvents.AsNoTracking().AnyAsync(e => e.Id == row.Id, ct)) return true;
        db.SeoEvents.Add(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505", ConstraintName: "PK_SeoEvents" })
        {
            db.Entry(row).State = EntityState.Detached;
        }
        return true;
    }

    public async Task<object> ReportAsync(int days, CancellationToken ct)
    {
        var retention = settings.Value.EffectiveRetentionDays;
        days = Math.Clamp(days, 1, retention);
        var to = clock.GetUtcNow().UtcDateTime;
        var from = to.AddDays(-days);
        var rows = await db.SeoEvents.AsNoTracking()
            .Where(e => e.OccurredAt >= from && e.OccurredAt < to &&
                (e.Event == SeoEventType.GuideToPms || e.Event == SeoEventType.DemoStart || e.Event == SeoEventType.InviteClick))
            .GroupBy(e => new { Path = e.UtmCampaign, Source = e.UtmSource, Group = e.UtmMedium })
            .Select(g => new
            {
                g.Key.Path,
                g.Key.Source,
                g.Key.Group,
                Guides = g.Count(e => e.Event == SeoEventType.GuideToPms),
                Demos = g.Count(e => e.Event == SeoEventType.DemoStart),
                Invites = g.Count(e => e.Event == SeoEventType.InviteClick),
            }).OrderBy(x => x.Path).ThenBy(x => x.Source).ToListAsync(ct);
        // No trusted inbox receipt provider exists. Null is distinct from a measured zero.
        return new { from, to, days, retention, rows, confirmed = (int?)null };
    }
}
