using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Search;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Memory;

public sealed partial class AgentMemoryService(
    AppDbContext db,
    IAgentReachReader reaches,
    IAgentAccess access,
    IAgentSettingsService settings,
    IFeatureFlags featureFlags,
    AgentMemorySubjects subjects,
    AgentMemorySettings known,
    TimeProvider clock) : IAgentMemory
{
    private const int MaxYearsAhead = 5;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<AgentMemoryView> RememberAsync(Guid orgId, string userId, AgentMemoryDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var reach = await WriterAsync(orgId, userId, ct);
        await EnsureOnAsync(orgId, ct);

        if (!AgentMemoryRules.IsWritable(draft.Scope) || !AgentMemoryRules.Accepts(draft.Scope, draft.SubjectType) || (draft.SubjectType is null) != (draft.SubjectId is null))
            throw new DomainRuleException("agent_memory_subject_invalid", "AgentMemorySubjectInvalid");

        var text = Clean(draft.Text);
        var expiresAt = Until(draft.ExpiresAt);
        var subject = draft.SubjectId is { } id ? await subjects.FindAsync(orgId, draft.SubjectType!, id, ct) ?? throw AgentErrors.MemorySubjectNotFound() : null;
        var propertyId = draft.Scope == AgentMemoryScope.Property ? subject!.Id : (Guid?)null;
        if (propertyId is not null && !reach.Reaches(propertyId))
            throw AgentErrors.MemorySubjectNotFound();
        if (propertyId is null && !AgentMemoryRules.ReachesOrganization(reach))
            throw new DomainForbiddenException("agent_memory_houses_only", "AgentMemoryHousesOnly");

        var now = Now;
        await using var transaction = await LockAsync(orgId, ct);
        var row = new AgentMemory
        {
            OrgId = orgId,
            Scope = draft.Scope,
            SubjectType = subject?.Type,
            SubjectId = subject?.Id,
            PropertyId = propertyId,
            Source = AgentMemorySource.Operator,
            Trust = AgentMemoryTrust.Explicit,
            CreatedByUserId = userId,
            CreatedAt = now,
        };
        var peers = await PeersAsync(row, ct);
        var key = AgentMemoryKey.Of(text, orgId, subject?.Label);
        var setting = await SettingAsync(row, key, ct);

        // Said twice is the same memory: it is written again as it was said now, and starts from today.
        if (peers.Find(peer => peer.Key == key.ToString() && peer.SubjectId == row.SubjectId) is { } same)
        {
            row = same;
        }
        else
        {
            if (await db.AgentMemories.CountAsync(m => m.OrgId == orgId && m.Source == AgentMemorySource.Operator, ct) >= AgentMemoryRules.MaxPerOrganization)
                throw new DomainRuleException("agent_memory_too_many", "AgentMemoryTooMany", AgentMemoryRules.MaxPerOrganization);
            db.AgentMemories.Add(row);
        }

        Write(row, text, key, expiresAt, userId, setting is not null, peers, now);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return await ViewAsync(row, userId, ct);
    }

    public async Task<Guid?> ProposeAsync(Guid orgId, AgentMemoryObservation observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (!await IsOnAsync(orgId, ct))
            return null;
        if (observation.Value.Text is { } text && (text.Length > AgentMemoryRules.MaxTextLength || AgentMemoryGuard.Refuse(text) is not null))
            return null;

        var now = Now;
        var key = observation.Key.ToString();
        await using var transaction = await LockAsync(orgId, ct);
        var row = new AgentMemory
        {
            OrgId = orgId,
            Scope = observation.Scope,
            SubjectType = observation.SubjectType,
            SubjectId = observation.SubjectId,
            PropertyId = observation.Scope == AgentMemoryScope.Property ? observation.SubjectId : null,
            Key = key,
            Source = observation.Source,
            Trust = AgentMemoryTrust.Inferred,
            CreatedAt = now,
        };
        var peers = (await PeersAsync(row, ct, AgentMemoryStatus.Rejected)).Where(peer => peer.SubjectId == row.SubjectId).ToList();
        if (peers.Exists(peer => peer.Key == key && peer.Status != AgentMemoryStatus.Proposed))
            return null;

        var settingsOfRow = await known.LoadAsync(orgId, HousesOf([row]), ct);
        var proposed = peers.Find(peer => peer.Key == key && peer.Status == AgentMemoryStatus.Proposed);
        if (settingsOfRow.Find(row.Scope, row.PropertyId, observation.Key, out var same) is not null && same)
        {
            if (proposed is { Source: not AgentMemorySource.Operator })
                db.AgentMemories.Remove(proposed);
            await SaveAsync();
            return null;
        }

        // The habit changed: the older proposal on the same thing is no longer true.
        db.AgentMemories.RemoveRange(peers.Where(peer =>
            peer != proposed && peer is { Status: AgentMemoryStatus.Proposed, Source: AgentMemorySource.Observed } && AgentMemoryKey.Parse(peer.Key).Contradicts(observation.Key)));
        if (proposed is null)
            db.AgentMemories.Add(proposed = row);

        proposed.Occurrences = Math.Max(proposed.Source == AgentMemorySource.Operator ? proposed.Occurrences : 0, observation.Cases);
        if (proposed.Source != AgentMemorySource.Operator)
            proposed.Value = observation.Value.ToJson();
        proposed.UpdatedAt = now;
        await SaveAsync();
        return proposed.Id;

        async Task SaveAsync()
        {
            await db.SaveChangesAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }
    }

    public async Task<AgentMemoryView> ConfirmAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var reach = await WriterAsync(orgId, userId, ct);
        await EnsureOnAsync(orgId, ct);

        var now = Now;
        await using var transaction = await LockAsync(orgId, ct);
        var row = await FindAsync(orgId, id, reach, ct);
        if (row.Status == AgentMemoryStatus.Active)
            return await ViewAsync(row, userId, ct);

        var key = AgentMemoryKey.Parse(row.Key);
        if ((await known.LoadAsync(orgId, HousesOf([row]), ct)).Find(row.Scope, row.PropertyId, key, out _) is { } setting)
            throw AgentErrors.MemoryInSettings(setting.Url);

        // The one that says the opposite leaves first: two active memories with one key are refused by the index.
        foreach (var other in (await PeersAsync(row, ct)).Where(peer => peer.Status == AgentMemoryStatus.Active && (Same(peer, row) || Clash(peer, row))))
            End(other, AgentMemoryStatus.Rejected, userId, now);
        await db.SaveChangesAsync(ct);

        row.Status = AgentMemoryStatus.Active;
        row.Trust = row.Source == AgentMemorySource.Operator ? AgentMemoryTrust.Explicit : AgentMemoryTrust.Confirmed;
        row.DecidedByUserId = userId;
        row.DecidedAt = now;
        row.UpdatedAt = now;
        if (row.SourceReference != AgentMemoryRules.UntilReference)
        {
            row.SourceReference = null;
            row.ExpiresAt = AgentMemoryRules.ExpiryOf(row.Scope, now);
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return await ViewAsync(row, userId, ct);
    }

    public async Task RejectAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var reach = await WriterAsync(orgId, userId, ct);
        await using var transaction = await LockAsync(orgId, ct);
        var row = await FindAsync(orgId, id, reach, ct);
        if (row.Status != AgentMemoryStatus.Proposed)
            throw new DomainConflictException("agent_memory_already_decided", "AgentMemoryAlreadyDecided");

        Drop(row, userId);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<AgentMemoryView>> ListAsync(Guid orgId, string userId, AgentMemoryFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (await reaches.ReachAsync(orgId, userId, ct) is not { } reach || !await access.CanAsync(orgId, userId, HostPermissions.AgentsRead, null, ct))
            throw AgentErrors.NoAccess();

        var now = Now;
        var rows = await Shown(db.AgentMemories.AsNoTracking().Where(m => m.OrgId == orgId), reach, now)
            .Where(m => filter.Status == null || m.Status == filter.Status)
            .Where(m => filter.Scope == null || m.Scope == filter.Scope)
            .OrderBy(m => m.Status == AgentMemoryStatus.Proposed ? 0 : 1).ThenByDescending(m => m.UpdatedAt).ThenBy(m => m.Id)
            .ToListAsync(ct);

        // A memory about something that is no longer there waits only to be deleted.
        var views = (await ViewsAsync(orgId, rows, userId, ct)).Where(view => view.Subject is null || view.Subject.Label is not null);
        return string.IsNullOrWhiteSpace(filter.Text) ? [.. views] : [.. Matching(views, rows, filter.Text)];
    }

    public async Task<AgentMemoryView> ChangeAsync(Guid orgId, string userId, Guid id, AgentMemoryChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var reach = await WriterAsync(orgId, userId, ct);
        await EnsureOnAsync(orgId, ct);

        var now = Now;
        var text = change.Text is null ? null : Clean(change.Text);
        var expiresAt = Until(change.ExpiresAt);
        await using var transaction = await LockAsync(orgId, ct);
        var row = await FindAsync(orgId, id, reach, ct);
        if (!AgentMemoryRules.IsWritable(row.Scope))
            throw new DomainRuleException("agent_memory_not_editable", "AgentMemoryNotEditable");

        if (text is not null)
        {
            var subject = row.SubjectId is { } subjectId ? await subjects.FindAsync(orgId, row.SubjectType!, subjectId, ct) : null;
            var key = AgentMemoryKey.Of(text, orgId, subject?.Label);
            var setting = await SettingAsync(row, key, ct);
            var peers = await PeersAsync(row, ct);
            var twins = peers.Where(peer => peer.Key == key.ToString() && peer.SubjectId == row.SubjectId).ToList();
            if (twins.Count > 0)
            {
                // Before the other key is written: the index refuses two active memories with the same one.
                db.AgentMemories.RemoveRange(twins);
                await db.SaveChangesAsync(ct);
            }

            var until = row.SourceReference == AgentMemoryRules.UntilReference ? row.ExpiresAt : null;
            Write(row, text, key, until, userId, setting is not null, [.. peers.Except(twins)], now);
            row.Occurrences = 1;
        }

        if (change.ClearsExpiry || expiresAt is not null)
        {
            row.ExpiresAt = expiresAt ?? AgentMemoryRules.ExpiryOf(row.Scope, now);
            row.SourceReference = expiresAt is null ? null : AgentMemoryRules.UntilReference;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return await ViewAsync(row, userId, ct);
    }

    public async Task DeleteAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var reach = await WriterAsync(orgId, userId, ct);
        await using var transaction = await LockAsync(orgId, ct);
        Drop(await FindAsync(orgId, id, reach, ct), userId);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    // The text is encrypted: it is searched after it has been read. The topics find «pulizie» also for who looks for «cleaning».
    private static IEnumerable<AgentMemoryView> Matching(IEnumerable<AgentMemoryView> views, List<AgentMemory> rows, string wanted)
    {
        var words = SearchText.Fold(wanted).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var topics = AgentMemoryVocabulary.TopicsOf(wanted);
        var topicsOf = rows.ToDictionary(row => row.Id, row => AgentMemoryKey.Parse(row.Key).Topics);
        return views.Where(view =>
        {
            var text = $" {SearchText.Fold($"{AgentLearningTexts.Memory(view.Value, view.Subject?.Label, CultureInfo.CurrentUICulture)} {view.Subject?.Label}")}";
            return Array.TrueForAll(words, word => text.Contains($" {word}", StringComparison.Ordinal)) || (topics.Count > 0 && topics.All(topic => topicsOf[view.Id].Contains(topic, StringComparer.Ordinal)));
        });
    }

    /// <summary>What a person can see: never the counts, a habit only once it has enough cases, and for who follows some houses only what is about them.</summary>
    internal static IQueryable<AgentMemory> Shown(IQueryable<AgentMemory> rows, AgentReach reach, DateTime now)
    {
        var houses = reach.PropertyIds?.ToList();
        var organization = AgentMemoryRules.ReachesOrganization(reach);
        return rows
            .Where(m => m.Status == AgentMemoryStatus.Active || (m.Status == AgentMemoryStatus.Proposed && (m.Source != AgentMemorySource.Observed || m.Occurrences >= AgentMemoryRules.CasesToPropose)))
            .Where(m => m.SourceReference == null || m.SourceReference != AgentMemoryRules.CountsReference)
            .Where(m => m.ExpiresAt == null || m.ExpiresAt > now)
            .Where(m => (m.PropertyId == null && organization) || (m.PropertyId != null && (houses == null || houses.Contains(m.PropertyId.Value))));
    }

    /// <summary>The setting that says something else about the same thing. When it says the same there is nothing to remember.</summary>
    private async Task<AgentMemorySetting?> SettingAsync(AgentMemory row, AgentMemoryKey key, CancellationToken ct)
    {
        var setting = (await known.LoadAsync(row.OrgId, HousesOf([row]), ct)).Find(row.Scope, row.PropertyId, key, out var same);
        return setting is not null && same ? throw AgentErrors.MemoryInSettings(setting.Url) : setting;
    }

    // What a person writes is theirs, also when CasaZen had noticed it first.
    private static void Write(AgentMemory row, string text, AgentMemoryKey key, DateTime? expiresAt, string userId, bool isSetting, List<AgentMemory> peers, DateTime now)
    {
        row.Key = key.ToString();
        var waits = isSetting || peers.Exists(peer => peer.Status == AgentMemoryStatus.Active && peer.Id != row.Id && Clash(peer, row));
        row.Value = AgentMemoryValue.Of(text).ToJson();
        row.Source = AgentMemorySource.Operator;
        row.Trust = AgentMemoryTrust.Explicit;
        row.Status = waits ? AgentMemoryStatus.Proposed : AgentMemoryStatus.Active;
        row.CreatedByUserId = userId;
        row.DecidedByUserId = waits ? null : userId;
        row.DecidedAt = waits ? null : now;
        row.ExpiresAt = expiresAt ?? AgentMemoryRules.ExpiryOf(row.Scope, now);
        row.SourceReference = expiresAt is null ? null : AgentMemoryRules.UntilReference;
        row.UpdatedAt = now;
    }

    // «No» to a habit is kept without its content, so the same one is not proposed again. What a person wrote leaves nothing behind.
    private void Drop(AgentMemory row, string userId)
    {
        if (row.Source == AgentMemorySource.Operator)
            db.AgentMemories.Remove(row);
        else
            End(row, AgentMemoryStatus.Rejected, userId, Now);
    }

    private void End(AgentMemory row, AgentMemoryStatus status, string? userId, DateTime now)
    {
        if (row.Source == AgentMemorySource.Operator)
        {
            db.AgentMemories.Remove(row);
            return;
        }

        row.Status = status;
        row.Value = AgentMemoryValue.Empty.ToJson();
        row.DecidedByUserId = userId;
        row.DecidedAt = now;
        row.UpdatedAt = now;
    }

    private async Task<List<AgentMemory>> PeersAsync(AgentMemory row, CancellationToken ct, params AgentMemoryStatus[] also)
    {
        AgentMemoryStatus[] statuses = [AgentMemoryStatus.Active, AgentMemoryStatus.Proposed, .. also];
        return await db.AgentMemories
            .Where(m => m.OrgId == row.OrgId && m.Scope == row.Scope && m.Id != row.Id && statuses.Contains(m.Status))
            .Where(m => m.SubjectId == row.SubjectId || m.Scope == AgentMemoryScope.Supplier)
            .ToListAsync(ct);
    }

    private static bool Same(AgentMemory one, AgentMemory two) => one.Key == two.Key && one.SubjectId == two.SubjectId;

    // Two suppliers cannot both be the first one to call: only there two different subjects can say the opposite of each other.
    private static bool Clash(AgentMemory one, AgentMemory two)
    {
        if (one.Scope != two.Scope)
            return false;

        var (first, second) = (AgentMemoryKey.Parse(one.Key), AgentMemoryKey.Parse(two.Key));
        return one.SubjectId == two.SubjectId ? first.Contradicts(second) : one.Scope == AgentMemoryScope.Supplier && first.CompetesWith(second);
    }

    private async Task<AgentMemory> FindAsync(Guid orgId, Guid id, AgentReach reach, CancellationToken ct) =>
        await Shown(db.AgentMemories.Where(m => m.OrgId == orgId && m.Id == id), reach, Now).FirstOrDefaultAsync(ct) ?? throw AgentErrors.MemoryNotFound();

    private async Task<AgentReach> WriterAsync(Guid orgId, string userId, CancellationToken ct) =>
        await reaches.ReachAsync(orgId, userId, ct) is { } reach && await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, null, ct) ? reach : throw AgentErrors.NoAccess();

    private async Task<bool> IsOnAsync(Guid orgId, CancellationToken ct) =>
        featureFlags.IsOn(FeatureFlags.AgentMemory) && (await settings.GetAsync(orgId, ct)).MemoryEnabled;

    private async Task EnsureOnAsync(Guid orgId, CancellationToken ct)
    {
        if (!await IsOnAsync(orgId, ct))
            throw AgentErrors.MemoryOff();
    }

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAsync(Guid orgId, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentMemory, orgId.ToString("N")));

    private static string Clean(string? text)
    {
        var clean = Spaces().Replace(text ?? string.Empty, " ").Trim();
        if (clean.Length == 0 || SearchText.Fold(clean).Length == 0)
            throw new DomainRuleException("agent_memory_text_required", "AgentMemoryTextRequired");
        if (clean.Length > AgentMemoryRules.MaxTextLength)
            throw new DomainRuleException("agent_memory_text_too_long", "AgentMemoryTextTooLong", AgentMemoryRules.MaxTextLength);
        if (AgentMemoryGuard.Refuse(clean) is { } reason)
        {
            throw new DomainRuleException("agent_memory_forbidden", $"AgentMemoryForbidden_{reason}")
            {
                Extensions = new Dictionary<string, object?> { ["reason"] = reason },
            };
        }

        return clean;
    }

    private DateTime? Until(DateTime? expiresAt)
    {
        if (expiresAt is not { } date)
            return null;

        var utc = date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : DateTime.SpecifyKind(date, DateTimeKind.Utc);
        return utc > Now && utc <= Now.AddYears(MaxYearsAhead) ? utc : throw new DomainRuleException("agent_memory_expiry_invalid", "AgentMemoryExpiryInvalid", MaxYearsAhead);
    }

    private static List<Guid> HousesOf(IEnumerable<AgentMemory> rows) => [.. rows.Select(row => row.PropertyId).OfType<Guid>().Distinct()];

    private async Task<AgentMemoryView> ViewAsync(AgentMemory row, string userId, CancellationToken ct) => (await ViewsAsync(row.OrgId, [row], userId, ct)).Single();

    // A proposal the settings already agree with has nothing left to ask.
    private async Task<List<AgentMemoryView>> ViewsAsync(Guid orgId, List<AgentMemory> rows, string userId, CancellationToken ct)
    {
        var labels = await subjects.LabelsAsync(orgId, [.. rows.Where(row => row is { SubjectId: not null, SubjectType: not null }).Select(row => (row.SubjectType!, row.SubjectId!.Value))], ct);
        var authorIds = rows.Select(row => row.CreatedByUserId).OfType<string>().Distinct().ToList();
        var authors = await db.Users.AsNoTracking().Where(user => authorIds.Contains(user.Id))
            .Select(user => new { user.Id, Name = user.FirstName + " " + user.LastName }).ToDictionaryAsync(user => user.Id, user => user.Name.Trim(), ct);
        var settingsOfRows = await known.LoadAsync(orgId, HousesOf(rows), ct);
        var active = rows.Exists(row => row.Status == AgentMemoryStatus.Proposed)
            ? await db.AgentMemories.AsNoTracking().Where(m => m.OrgId == orgId && m.Status == AgentMemoryStatus.Active && m.Scope != AgentMemoryScope.GuestRequests).ToListAsync(ct)
            : [];

        var views = new List<AgentMemoryView>(rows.Count);
        foreach (var row in rows)
        {
            var setting = settingsOfRows.Find(row.Scope, row.PropertyId, AgentMemoryKey.Parse(row.Key), out var same);
            if (same && row.Status == AgentMemoryStatus.Proposed)
                continue;

            views.Add(new AgentMemoryView(
                row.Id,
                row.Scope,
                row is { SubjectType: { } type, SubjectId: { } id } ? new AgentMemorySubjectView(type, id, labels.GetValueOrDefault((type, id))) : null,
                AgentMemoryValue.FromStored(row.Value),
                row.Source,
                row.Trust,
                row.Status,
                row.Occurrences,
                row.CreatedByUserId is { } author ? authors.GetValueOrDefault(author) : null,
                row.CreatedByUserId == userId,
                row.CreatedAt,
                row.DecidedAt,
                row.LastUsedAt,
                row.ExpiresAt,
                row.SourceReference == AgentMemoryRules.UntilReference,
                row is { Status: AgentMemoryStatus.Proposed, SourceReference: AgentMemoryRules.RecheckReference },
                row.Status == AgentMemoryStatus.Proposed ? [.. active.Where(other => other.Id != row.Id && Clash(other, row)).Select(other => other.Id)] : [],
                setting));
        }

        return views;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
