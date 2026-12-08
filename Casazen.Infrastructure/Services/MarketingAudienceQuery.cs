using System.Linq.Expressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The audience of a group, chosen by the database: the rules become one predicate (<see cref="MarketingSegmentPredicate"/>), so a count and the
/// recipients read only the contacts of the profiles that match.
/// </summary>
/// <remarks>
/// <para>The address is encrypted at rest, so two checks need its decrypted value and run in memory, on the contacts of the audience only: the
/// reserved domains that are never delivered (<see cref="ReservedEmailDomains"/>), and a suppression entry made before the keyed index, which
/// holds the plain hash of the address (read only when the org has an entry at all).</para>
/// <para>The monthly limit counts a person once across the merges: the deliveries of a merged profile count for the profile that took its place.</para>
/// </remarks>
internal sealed class MarketingAudienceQuery(AppDbContext db, TimeProvider timeProvider)
{
    public sealed record Counts(int Reachable, int Eligible, int Matching);

    public async Task<List<GuestContact>> RecipientsAsync(Condition condition, HostScope scope, Guid? propertyId, bool applyMonthlyCap, CancellationToken ct)
    {
        var orgId = scope.OrgId;
        var profiles = await MatchingAsync(condition, scope, propertyId, ct);
        if (applyMonthlyCap)
        {
            if (await CappedAsync(orgId, ct) is not { } capped) return [];
            profiles = profiles.Where(p => !capped.Contains(p.Id));
        }

        var contacts = await (from contact in Candidates(scope, propertyId)
                              join profile in profiles on contact.GuestCrmProfileId equals profile.Id
                              orderby profile.Id, contact.ConfirmedAt descending, contact.Id
                              select contact).ToListAsync(ct);
        var legacy = await LegacySuppressionAsync(orgId, ct);
        var chosen = new HashSet<Guid>();
        return contacts
            .Where(contact => Deliverable(contact.Value, legacy))
            .Where(contact => chosen.Add(contact.GuestCrmProfileId!.Value))
            .ToList();
    }

    public async Task<Counts> CountAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken ct)
    {
        var orgId = scope.OrgId;
        var profiles = await MatchingAsync(condition, scope, propertyId, ct);
        var matching = await profiles.CountAsync(ct);
        if (matching == 0) return new Counts(0, 0, 0);

        var capped = await CappedAsync(orgId, ct);
        var legacy = await LegacySuppressionAsync(orgId, ct);
        var rows = await (from contact in Candidates(scope, propertyId)
                          join profile in profiles on contact.GuestCrmProfileId equals profile.Id
                          select new { ProfileId = profile.Id, contact.Value }).ToListAsync(ct);
        var reached = rows.Where(row => Deliverable(row.Value, legacy)).Select(row => row.ProfileId).ToHashSet();
        return new Counts(capped is null ? 0 : reached.Count(id => !capped.Contains(id)), reached.Count, matching);
    }

    private static bool Deliverable(string address, HashSet<string>? legacySuppression) =>
        !ReservedEmailDomains.IsNeverDeliveredAddress(address)
        && (legacySuppression is null || !legacySuppression.Contains(SuppressionService.LegacyEmailHash(address)));

    private async Task<IQueryable<GuestCrmProfile>> MatchingAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken ct)
    {
        var orgId = scope.OrgId;
        var settings = await db.Set<MarketingStudioSettings>().AsNoTracking().Where(s => s.OrgId == orgId)
            .Select(s => new { s.LoyalStays, s.LostMonths }).FirstOrDefaultAsync(ct);
        var upcoming = db.Bookings.AsNoTracking().Where(b => b.OrgId == orgId).Where(GuestMatchRules.UpcomingOf(timeProvider.TodayInRome()));
        Expression<Func<GuestCrmProfile, bool>> hasUpcoming = p => upcoming.Any(b => b.Guest.GuestCrmProfileId == p.Id);
        var context = new MarketingSegmentContext(
            timeProvider.GetUtcNow().UtcDateTime,
            settings?.LoyalStays ?? 3,
            settings?.LostMonths ?? 24,
            hasUpcoming,
            values => HasAnyTag(orgId, values));

        var profiles = db.GuestCrmProfiles.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.MergedIntoProfileId == null)
            .Where(MarketingSegmentPredicate.Build(condition, context));
        if (await PropertiesAsync(scope, propertyId, ct) is { } properties)
            profiles = profiles.Where(MarketingSegmentPredicate.InAnyProperty(properties));
        return profiles;
    }

    private async Task<List<Guid>?> PropertiesAsync(HostScope scope, Guid? propertyId, CancellationToken ct)
    {
        if (!propertyId.HasValue && scope.IsOrgWide) return null;
        return await db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId).InScope(scope)
            .Where(p => !propertyId.HasValue || p.Id == propertyId).Select(p => p.Id).ToListAsync(ct);
    }

    private Expression<Func<GuestCrmProfile, bool>> HasAnyTag(Guid orgId, string[] values)
    {
        if (!db.Database.IsNpgsql())
            return p => TagsMatch(p.TagsJson, p.MarketingCategoryOverridesJson, values);

        var lowered = values.Select(value => value.ToLowerInvariant()).Distinct().ToArray();

        // The tags and the interests are JSON in text columns written by the serializer; a value that is not the expected JSON shape is read as
        // no tags rather than failing the whole audience. CASE is the only order PostgreSQL guarantees, so each cast sits behind its own CASE.
        var tagged = db.Database.SqlQuery<Guid>($$"""
            SELECT p."Id" AS "Value"
            FROM "GuestCrmProfiles" AS p
            WHERE p."OrgId" = {{orgId}}
              AND (EXISTS (
                    SELECT 1
                    FROM jsonb_array_elements_text(CASE WHEN left(btrim(p."TagsJson"), 1) = '[' THEN p."TagsJson"::jsonb ELSE '[]'::jsonb END) AS t(v)
                    WHERE lower(btrim(t.v)) = ANY({{lowered}}))
                OR EXISTS (
                    SELECT 1
                    FROM jsonb_array_elements_text(COALESCE(
                        CASE WHEN left(btrim(p."MarketingCategoryOverridesJson"), 1) = '{' THEN
                            CASE WHEN jsonb_typeof(p."MarketingCategoryOverridesJson"::jsonb -> 'Interests') = 'array'
                                THEN p."MarketingCategoryOverridesJson"::jsonb -> 'Interests' END
                        END,
                        '[]'::jsonb)) AS i(v)
                    WHERE lower(i.v) = ANY({{lowered}})))
            """);
        return p => tagged.Contains(p.Id);
    }

    internal static bool TagsMatch(string tagsJson, string overridesJson, string[] values) =>
        MarketingGuestCategories.EffectiveTags(new GuestCrmProfile { TagsJson = tagsJson, MarketingCategoryOverridesJson = overridesJson })
            .Intersect(values, StringComparer.OrdinalIgnoreCase).Any();

    private IQueryable<GuestContact> Candidates(HostScope scope, Guid? propertyId)
    {
        var orgId = scope.OrgId;
        var erased = db.Guests.Where(guest => guest.OrgId == orgId
            && (guest.DataAnonymizedDate != null || guest.IsDeleted || guest.ErasureRequested));
        var contacts = db.GuestContacts.AsNoTracking().Where(CrmContactRules.MarketableEmail)
            .Where(c => c.OrgId == orgId
                && c.GuestCrmProfileId != null
                && !erased.Any(guest => guest.Id == c.GuestId)
                && !db.SuppressionListEntries.Any(e => e.OrgId == orgId && e.EmailHash == c.ValueHash));
        if (scope.IsOrgWide && propertyId is null)
            return contacts;

        var reachable = db.Properties.AsNoTracking().Where(p => p.OrgId == orgId).InScope(scope);
        if (propertyId is { } property)
            reachable = reachable.Where(p => p.Id == property);
        var propertyIds = reachable.Select(p => p.Id);
        var stays = db.Bookings.AsNoTracking().Where(booking => booking.OrgId == orgId && propertyIds.Contains(booking.PropertyId));
        return contacts.Where(contact => db.GuestContactSources.Any(source => source.OrgId == orgId
            && source.GuestContactId == contact.Id
            && ((source.GuestId != null
                    && !erased.Any(guest => guest.Id == source.GuestId)
                    && stays.Any(booking => booking.GuestId == source.GuestId))
                || (source.PropertyId != null && propertyIds.Contains(source.PropertyId.Value)))));
    }

    private async Task<HashSet<string>?> LegacySuppressionAsync(Guid orgId, CancellationToken ct)
    {
        if (!await db.SuppressionListEntries.AnyAsync(e => e.OrgId == orgId, ct)) return null;
        return (await db.SuppressionListEntries.AsNoTracking().Where(e => e.OrgId == orgId).Select(e => e.EmailHash).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The living profiles that reached the monthly limit of the org, the deliveries of their merged profiles included; <c>null</c> when the limit
    /// is zero and nobody can be written to.
    /// </summary>
    public async Task<HashSet<Guid>?> CappedAsync(Guid orgId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var month = now.Year * 100 + now.Month;
        var limit = await db.Set<MarketingStudioSettings>().Where(s => s.OrgId == orgId)
            .Select(s => (int?)s.MonthlyEmailLimit).SingleOrDefaultAsync(ct) ?? 2;
        if (limit <= 0) return null;

        var sent = await db.CampaignDeliveries.AsNoTracking().Where(d => d.OrgId == orgId && d.Month == month)
            .GroupBy(d => d.ProfileId).Select(g => new { ProfileId = g.Key, Count = g.Count() }).ToListAsync(ct);
        var survivors = await CrmProfileFamily.SurvivorsAsync(db, orgId, sent.Select(row => row.ProfileId).ToList(), ct);
        return sent.GroupBy(row => survivors[row.ProfileId])
            .Where(person => person.Sum(row => row.Count) >= Math.Min(limit, 2))
            .Select(person => person.Key)
            .ToHashSet();
    }
}
