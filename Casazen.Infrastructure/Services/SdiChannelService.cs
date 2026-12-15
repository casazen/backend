using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.OrgTeam;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="ISdiChannelService"/>
public sealed class SdiChannelService(
    AppDbContext db,
    TimeProvider timeProvider,
    ILogger<SdiChannelService> logger,
    IActivityLog? activityLog = null,
    IConfiguration? configuration = null) : ISdiChannelService
{
    public const string ActivityPart = "sdiChannel";

    public async Task<SdiChannelSetting> GetAsync(Guid orgId, CancellationToken ct = default)
    {
        var org = await db.Orgs.AsNoTracking()
            .Where(o => o.Id == orgId)
            .Select(o => new SdiChannelSetting(o.SdiChannel, o.SdiChannelChangedAt))
            .FirstOrDefaultAsync(ct);
        return org ?? throw OrgNotFound(orgId);
    }

    public async Task<SdiChannelSetting> SetAsync(Guid orgId, SdiChannel channel, string? changedByUserId, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(channel))
            throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unknown SDI channel");

        var org = await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, ct) ?? throw OrgNotFound(orgId);
        if (org.SdiChannel == channel)
            return new SdiChannelSetting(org.SdiChannel, org.SdiChannelChangedAt);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var actor = changedByUserId is { Length: > 0 and <= OrgActivityCatalog.MaxIdLength } ? changedByUserId : null;
        activityLog?.Record(OrgActivity.Of(org.Id, OrgActivityType.OrgSettingsChanged, actor, org.Id.ToString(), (OrgActivityDetailKeys.Part, ActivityPart)));
        org.SdiChannel = channel;
        org.SdiChannelChangedAt = now;
        org.SdiChannelChangedByUserId = actor;
        org.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Org {OrgId} now sends its electronic invoices to the SDI through channel {Channel}", org.Id, channel);
        return new SdiChannelSetting(org.SdiChannel, org.SdiChannelChangedAt);
    }

    private sealed class Usage
    {
        public Guid OrgId { get; set; }
        public int Attempts { get; set; }
        public int Accepted { get; set; }
    }

    public async Task<IReadOnlyList<SdiOrgUsage>> UsageAsync(int year, int month, CancellationToken ct = default)
    {
        var first = new DateOnly(year, month, 1);
        var from = RomeCalendar.StartOfDayUtc(first);
        var to = RomeCalendar.StartOfDayUtc(first.AddMonths(1));

        var counts = await db.SdiSubmissionAttempts
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(a => a.AttemptedAt >= from && a.AttemptedAt < to)
            .GroupBy(a => a.OrgId)
            .Select(g => new { OrgId = g.Key, Attempts = g.Count(), Accepted = g.Count(a => a.Accepted) })
            .ToListAsync(ct);
        var sent = counts.Select(c => c.OrgId).ToList();

        if (configuration != null && SdiSendUsage.Enabled(configuration) && db.Database.IsNpgsql())
        {
            var activity = await db.Database.SqlQuery<Usage>($"""
                SELECT "OrgId", count(*) FILTER (WHERE "Kind" IN ('attempt_ok','attempt_failed'))::int AS "Attempts",
                    count(*) FILTER (WHERE "Kind"='attempt_ok')::int AS "Accepted"
                FROM "SdiQuotaEvents" WHERE "Period" = {first} GROUP BY "OrgId"
                """).ToListAsync(ct);
            sent.AddRange(activity.Select(a => a.OrgId));
            counts.AddRange(activity.Select(a => new { a.OrgId, a.Attempts, a.Accepted }));
        }

        var orgs = await db.Orgs.AsNoTracking()
            .Where(o => sent.Contains(o.Id) || o.SdiChannel == SdiChannel.CasaZen)
            .Select(o => new { o.Id, o.Name, o.SdiChannel })
            .ToListAsync(ct);

        var byOrg = counts.GroupBy(c => c.OrgId).ToDictionary(g => g.Key,
            g => new { Attempts = g.Sum(c => c.Attempts), Accepted = g.Sum(c => c.Accepted) });
        return orgs
            .Select(o => byOrg.TryGetValue(o.Id, out var c)
                ? new SdiOrgUsage(o.Id, o.Name, o.SdiChannel, c.Attempts, c.Accepted)
                : new SdiOrgUsage(o.Id, o.Name, o.SdiChannel, 0, 0))
            .OrderByDescending(u => u.Attempts)
            .ThenBy(u => u.OrgName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static NotFoundException OrgNotFound(Guid orgId) =>
        new($"Org {orgId} was not found") { Code = "org_not_found", MessageKey = "NoOrganizationAssigned" };
}
