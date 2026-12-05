using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed record CrmReconcileOutcome(int GuestsMoved, int ContactsMoved, int ProposalsMoved, int ProposalsDropped, int ProfilesRead, int ProfilesUpdated, bool Completed);

/// <summary>
/// Brings the CRM profiles of one org back in line with the bookings, for what no event announces: a booking becomes a stay when its check-out
/// date passes, a no-show stops counting, a guest record moves to another profile at check-in. First the rows left pointing at a merged profile
/// (guests, contacts, proposals: a writer that read the profile before the merge) are moved to the profile that took its place; then every
/// living profile is computed again and only the ones that differ are written, page by page, each page under the org lock of the CRM profiles.
/// Run in a scope under the org (<see cref="CrmSyncScopes"/>); the logs carry ids and counts only.
/// </summary>
public sealed class CrmProfileReconciler(AppDbContext db, TimeProvider timeProvider, ILogger<CrmProfileReconciler> logger)
{
    public const int PageSize = 500;

    public async Task<CrmReconcileOutcome> ReconcileOrgAsync(Guid orgId, Func<bool> outOfTime, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outOfTime);

        var (guestsMoved, contactsMoved, proposalsMoved, proposalsDropped) = await RepairStrandedAsync(orgId, cancellationToken);

        var ids = await db.GuestCrmProfiles
            .AsNoTracking()
            .Where(p => p.OrgId == orgId && p.MergedIntoProfileId == null)
            .OrderBy(p => p.Id)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

        int read = 0, updated = 0;
        var completed = true;
        foreach (var page in ids.Chunk(PageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (outOfTime())
            {
                completed = false;
                break;
            }

            read += page.Length;
            updated += await ReconcilePageAsync(orgId, page, cancellationToken);
            db.ChangeTracker.Clear();
        }

        if (guestsMoved + contactsMoved + proposalsMoved + proposalsDropped + updated > 0)
        {
            logger.LogInformation(
                "CRM reconcile of org {OrgId}: {Guests} guests, {Contacts} contacts and {Proposals} proposals moved off merged profiles, {Dropped} proposals dropped, {Updated} of {Read} profiles updated",
                orgId,
                guestsMoved,
                contactsMoved,
                proposalsMoved,
                proposalsDropped,
                updated,
                read);
        }

        return new CrmReconcileOutcome(guestsMoved, contactsMoved, proposalsMoved, proposalsDropped, read, updated, completed);
    }

    private async Task<int> ReconcilePageAsync(Guid orgId, Guid[] page, CancellationToken cancellationToken)
    {
        var today = timeProvider.TodayInRome();
        var profiles = await db.GuestCrmProfiles.AsNoTracking().Where(p => p.OrgId == orgId && page.Contains(p.Id)).ToListAsync(cancellationToken);
        var facts = await CrmProfileAggregates.FactsByProfileAsync(db, orgId, page, [], cancellationToken);
        var drifted = profiles
            .Where(p => p.MergedIntoProfileId is null && CrmProfileAggregates.Differs(p, CrmProfileAggregates.Compute(facts[p.Id].ToList(), p, today)))
            .Select(p => p.Id)
            .ToList();
        if (drifted.Count == 0)
            return 0;

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.CrmProfileMerge, orgId.ToString("N")));
        var updated = await RecomputeAsync(orgId, drifted, today, cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    private async Task<int> RecomputeAsync(Guid orgId, IReadOnlyCollection<Guid> profileIds, DateTime today, CancellationToken cancellationToken)
    {
        var tracked = await db.GuestCrmProfiles
            .Where(p => p.OrgId == orgId && p.MergedIntoProfileId == null && profileIds.Contains(p.Id))
            .ToListAsync(cancellationToken);
        var facts = await CrmProfileAggregates.FactsByProfileAsync(db, orgId, profileIds, [], cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var updated = tracked.Count(profile => CrmProfileAggregates.Apply(profile, CrmProfileAggregates.Compute(facts[profile.Id].ToList(), profile, today), now));
        if (updated > 0)
            await db.SaveChangesAsync(cancellationToken);
        return updated;
    }

    /// <summary>
    /// Guests, contacts and open proposals that still point at a merged profile go to the living profile at the end of its merges. Read first
    /// without a lock; the lock is taken only for an org that has some, and what is moved is read again inside it.
    /// </summary>
    private async Task<(int Guests, int Contacts, int ProposalsMoved, int ProposalsDropped)> RepairStrandedAsync(Guid orgId, CancellationToken cancellationToken)
    {
        if (!await HasStrandedAsync(orgId, cancellationToken))
            return (0, 0, 0, 0);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.CrmProfileMerge, orgId.ToString("N")));

        var tombstones = Tombstones(orgId);
        var guests = await db.Guests
            .AsNoTracking()
            .Where(g => g.OrgId == orgId && g.GuestCrmProfileId != null && tombstones.Contains(g.GuestCrmProfileId.Value))
            .Select(g => new { g.Id, ProfileId = g.GuestCrmProfileId!.Value })
            .ToListAsync(cancellationToken);
        var contacts = await db.GuestContacts
            .AsNoTracking()
            .Where(c => c.OrgId == orgId && c.GuestCrmProfileId != null && tombstones.Contains(c.GuestCrmProfileId.Value))
            .Select(c => new { c.Id, ProfileId = c.GuestCrmProfileId!.Value })
            .ToListAsync(cancellationToken);
        var proposals = await db.GuestMergeCandidates
            .Where(m => m.OrgId == orgId && m.Status == GuestMergeStatus.Proposed
                && (tombstones.Contains(m.ProfileAId) || tombstones.Contains(m.ProfileBId)))
            .ToListAsync(cancellationToken);

        var survivors = new Dictionary<Guid, Guid?>();
        async Task<Guid?> SurvivorOf(Guid profileId)
        {
            if (!survivors.TryGetValue(profileId, out var survivor))
                survivors[profileId] = survivor = await CrmProfileFamily.SurvivorIdAsync(db, orgId, profileId, cancellationToken);
            return survivor;
        }

        var touched = new HashSet<Guid>();
        var guestsMoved = 0;
        foreach (var row in guests)
        {
            if (await SurvivorOf(row.ProfileId) is not { } target)
                continue;

            var guest = new Guest { Id = row.Id, OrgId = orgId, GuestCrmProfileId = row.ProfileId };
            db.Guests.Attach(guest);
            guest.GuestCrmProfileId = target;
            touched.Add(target);
            guestsMoved++;
        }

        var contactsMoved = 0;
        foreach (var row in contacts)
        {
            if (await SurvivorOf(row.ProfileId) is not { } target)
                continue;

            var contact = new GuestContact { Id = row.Id, OrgId = orgId, GuestCrmProfileId = row.ProfileId };
            db.GuestContacts.Attach(contact);
            contact.GuestCrmProfileId = target;
            contactsMoved++;
        }

        var (moved, dropped) = await RepointProposalsAsync(orgId, proposals, SurvivorOf, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (touched.Count > 0)
            await RecomputeAsync(orgId, touched, timeProvider.TodayInRome(), cancellationToken);

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return (guestsMoved, contactsMoved, moved, dropped);
    }

    private async Task<(int Moved, int Dropped)> RepointProposalsAsync(
        Guid orgId,
        List<GuestMergeCandidate> proposals,
        Func<Guid, Task<Guid?>> survivorOf,
        CancellationToken cancellationToken)
    {
        if (proposals.Count == 0)
            return (0, 0);

        var repaired = proposals.Select(p => p.Id).ToList();
        var ends = new Dictionary<Guid, (Guid? A, Guid? B)>();
        foreach (var proposal in proposals)
            ends[proposal.Id] = (await survivorOf(proposal.ProfileAId), await survivorOf(proposal.ProfileBId));

        var involved = ends.Values.SelectMany(end => new[] { end.A, end.B }).OfType<Guid>().Distinct().ToList();
        var known = (await db.GuestMergeCandidates
                .AsNoTracking()
                .Where(m => m.OrgId == orgId && !repaired.Contains(m.Id) && (involved.Contains(m.ProfileAId) || involved.Contains(m.ProfileBId)))
                .Select(m => new { m.ProfileAId, m.ProfileBId })
                .ToListAsync(cancellationToken))
            .Select(m => (m.ProfileAId, m.ProfileBId))
            .ToHashSet();

        int moved = 0, dropped = 0;
        foreach (var proposal in proposals.OrderByDescending(p => p.Score).ThenBy(p => p.Id))
        {
            var (a, b) = ends[proposal.Id];
            if (a is not { } first || b is not { } second || first == second || !known.Add(GuestMatchRules.OrderPair(first, second)))
            {
                db.GuestMergeCandidates.Remove(proposal);
                dropped++;
                continue;
            }

            (proposal.ProfileAId, proposal.ProfileBId) = GuestMatchRules.OrderPair(first, second);
            moved++;
        }

        return (moved, dropped);
    }

    private async Task<bool> HasStrandedAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var tombstones = Tombstones(orgId);
        return await db.Guests.AnyAsync(g => g.OrgId == orgId && g.GuestCrmProfileId != null && tombstones.Contains(g.GuestCrmProfileId.Value), cancellationToken)
            || await db.GuestContacts.AnyAsync(c => c.OrgId == orgId && c.GuestCrmProfileId != null && tombstones.Contains(c.GuestCrmProfileId.Value), cancellationToken)
            || await db.GuestMergeCandidates.AnyAsync(
                m => m.OrgId == orgId && m.Status == GuestMergeStatus.Proposed && (tombstones.Contains(m.ProfileAId) || tombstones.Contains(m.ProfileBId)),
                cancellationToken);
    }

    private IQueryable<Guid> Tombstones(Guid orgId) =>
        db.GuestCrmProfiles.Where(p => p.OrgId == orgId && p.MergedIntoProfileId != null).Select(p => p.Id);
}
