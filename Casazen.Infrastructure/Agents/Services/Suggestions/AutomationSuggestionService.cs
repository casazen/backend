using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Memory;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Suggestions;

public sealed class AutomationSuggestionService(
    AppDbContext db,
    IAgentAccess access,
    IAgentSettingsService settings,
    AutomationCoverage coverage,
    AgentMemorySubjects subjects,
    IAgentSuggestionPublisher publisher,
    IFeatureFlags featureFlags,
    IConfiguration configuration,
    IOptions<AutomationSuggestionOptions> options,
    TimeProvider clock) : IAutomationSuggestions
{
    // The time to answer the questions of a request without starting over.
    private const int RequestDays = 7;

    private const int DaysOfAMonth = 30;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<AutomationSuggestionView>> ListAsync(Guid orgId, string userId, CancellationToken ct)
    {
        if (!await access.CanAsync(orgId, userId, HostPermissions.AgentsRead, null, ct))
            throw AgentErrors.NoAccess();
        if (!(await settings.GetAsync(orgId, ct)).SuggestionsEnabled)
            return [];

        var rows = await db.AutomationSuggestions.AsNoTracking()
            .Where(s => s.OrgId == orgId && s.UserId == userId && s.Status != AutomationSuggestionStatus.Accepted)
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        var now = Now;
        var covered = await coverage.LoadAsync(orgId, userId, ct);
        var views = rows
            .Select(row => (Row: row, Pattern: PatternOf(row), Kind: OperatorActionCatalog.Find(row.ActionCode)))
            // What a person refused stays in the list, so the refusal can be taken back; what is already done by a flow has nothing to propose.
            .Where(entry => entry.Kind is not null && (entry.Row.Status == AutomationSuggestionStatus.Dismissed || (covered.CanDo(entry.Kind) && !covered.Covers(entry.Kind, entry.Row.PropertyId, entry.Pattern.Moment))))
            .Select(entry => (entry.Row, entry.Pattern, Status: StatusOf(entry.Row, now), Saved: entry.Kind!.MinutesSaved * (decimal)entry.Row.Count * DaysOfAMonth / Math.Max(1, entry.Row.WindowDays)))
            .OrderBy(entry => entry.Status).ThenByDescending(entry => entry.Saved).ThenByDescending(entry => entry.Row.UpdatedAt).ThenBy(entry => entry.Row.Id)
            .ToList();
        var names = await NamesAsync(orgId, [.. views.Select(entry => entry.Pattern)], ct);
        return [.. views.Select((entry, index) => new AutomationSuggestionView(entry.Row.Id, entry.Row.Signature, entry.Pattern, KindOf(entry.Pattern), entry.Status, names[index]))];
    }

    public async Task<AgentRequest> AcceptAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        await using var transaction = await LockAsync(orgId, userId, ct);
        var row = await FindAsync(orgId, userId, id, ct);
        if (row.Status == AutomationSuggestionStatus.Accepted)
            throw new DomainConflictException("agent_suggestion_already_accepted", "AgentSuggestionAlreadyAccepted");

        var pattern = PatternOf(row);
        var covered = await coverage.LoadAsync(orgId, userId, ct);
        if (OperatorActionCatalog.Find(row.ActionCode) is not { } kind || !covered.CanDo(kind) || covered.Covers(kind, row.PropertyId, pattern.Moment))
            throw new DomainConflictException("agent_suggestion_covered", "AgentSuggestionCovered");

        var now = Now;
        var text = AgentLearningTexts.Request(pattern, (await NamesAsync(orgId, [pattern], ct))[0], CultureInfo.CurrentUICulture);
        var request = new AgentRequest
        {
            OrgId = orgId,
            UserId = userId,
            Text = text,
            StateJson = AgentRequestState.StartingFrom(text).ToJson(),
            Status = AgentRequestStatus.Asking,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddDays(RequestDays),
        };
        db.AgentRequests.Add(request);
        Move(row, AutomationSuggestionStatus.Accepted, now);
        await SaveAsync(transaction, ct);
        return request;
    }

    public async Task SnoozeAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        await using var transaction = await LockAsync(orgId, userId, ct);
        var row = await FindAsync(orgId, userId, id, ct);
        if (row.Status is AutomationSuggestionStatus.Accepted or AutomationSuggestionStatus.Dismissed)
            throw AlreadyDecided();

        var now = Now;
        Move(row, AutomationSuggestionStatus.Snoozed, now);
        row.SnoozedUntil = now.AddDays(options.Value.SnoozeDays);
        await SaveAsync(transaction, ct);
    }

    public async Task DismissAsync(Guid orgId, string userId, Guid id, bool forever, CancellationToken ct)
    {
        await using var transaction = await LockAsync(orgId, userId, ct);
        var row = await FindAsync(orgId, userId, id, ct);
        if (row.Status == AutomationSuggestionStatus.Accepted)
            throw AlreadyDecided();

        Move(row, forever ? AutomationSuggestionStatus.Dismissed : AutomationSuggestionStatus.Proposed, Now);
        await SaveAsync(transaction, ct);
    }

    public async Task RecognizeAsync(Guid orgId, string userId, string? justDone, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AutomationSuggestions)
            || !(await settings.GetAsync(orgId, ct)).SuggestionsEnabled
            || !await CommercialModuleAccess.HasAsync(db, orgId, CommercialAddon.Ai, configuration, ct)
            || !await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, null, ct))
        {
            return;
        }

        var patterns = AutomationPatternFinder.Find(await CountsAsync(orgId, userId, ct), RomeCalendar.DateInRome(Now), options.Value);
        var covered = await coverage.LoadAsync(orgId, userId, ct);
        var useful = patterns.Where(pattern => OperatorActionCatalog.Find(pattern.ActionCode) is { } kind && covered.CanDo(kind) && !covered.Covers(kind, pattern.PropertyId, pattern.Moment)).ToList();

        Guid? told;
        await using (var transaction = await LockAsync(orgId, userId, ct))
        {
            var now = Now;
            var rows = await db.AutomationSuggestions.Where(s => s.OrgId == orgId && s.UserId == userId).ToListAsync(ct);
            ComeBack(rows, now);
            Forget(rows, now);
            var current = Refresh(orgId, userId, rows, useful, now);
            told = justDone is null ? null : Choose(rows, [.. current.Where(row => row.ActionCode == justDone)], now);
            await SaveAsync(transaction, ct);
        }

        if (told is { } id)
            await publisher.SuggestedAsync(orgId, userId, id, ct);
    }

    private async Task<List<OperatorActionCount>> CountsAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var days = Math.Max(options.Value.WindowDays, 7 * (options.Value.WeeksInARow + 1));
        var since = RomeCalendar.StartOfDayUtc(RomeCalendar.DateInRome(Now).AddDays(-days));
        var rows = await db.OperatorActions.AsNoTracking()
            .Where(a => a.OrgId == orgId && a.UserId == userId && a.OccurredAt >= since)
            .GroupBy(a => new { a.ActionCode, a.SubjectType, a.PropertyId, a.Moment, a.Conditions, Day = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(a.OccurredAt, RomeCalendar.TimeZoneId).Date })
            .Select(group => new { group.Key.ActionCode, group.Key.SubjectType, group.Key.PropertyId, group.Key.Moment, group.Key.Conditions, group.Key.Day, Times = group.Count() })
            .ToListAsync(ct);
        return rows.ConvertAll(row => new OperatorActionCount(row.ActionCode, row.SubjectType, row.PropertyId, row.Moment, row.Conditions, DateOnly.FromDateTime(row.Day), row.Times));
    }

    // «Non ora» ends by itself. A yes that never became a flow does too: the person is still doing the work by hand.
    private void ComeBack(List<AutomationSuggestion> rows, DateTime now)
    {
        foreach (var row in rows.Where(row => (row.Status == AutomationSuggestionStatus.Snoozed && row.SnoozedUntil <= now)
                                              || (row is { Status: AutomationSuggestionStatus.Accepted, FlowId: null } && row.UpdatedAt <= now.AddDays(-options.Value.SnoozeDays))))
        {
            Move(row, AutomationSuggestionStatus.Proposed, now);
            row.NotifiedAt = null;
        }
    }

    // A habit that is gone is not proposed any longer. The refusals stay: they are what keeps it from coming back.
    private void Forget(List<AutomationSuggestion> rows, DateTime now)
    {
        var before = now.AddDays(-options.Value.WindowDays);
        foreach (var row in rows.Where(row => row.Status == AutomationSuggestionStatus.Proposed && row.UpdatedAt < before).ToList())
        {
            db.AutomationSuggestions.Remove(row);
            rows.Remove(row);
        }
    }

    /// <returns>The suggestions still open, as they are now.</returns>
    private List<AutomationSuggestion> Refresh(Guid orgId, string userId, List<AutomationSuggestion> rows, List<AutomationPattern> patterns, DateTime now)
    {
        var refused = rows.Where(row => row.Status is AutomationSuggestionStatus.Dismissed or AutomationSuggestionStatus.Snoozed).Select(row => (row.ActionCode, Detail: AutomationSuggestionDetail.FromStored(row.DetailJson))).ToList();
        var open = new List<AutomationSuggestion>();
        foreach (var pattern in patterns)
        {
            var signature = pattern.Signature();
            var row = rows.Find(row => row.Signature == signature);
            if (row is null)
            {
                if (refused.Exists(no => pattern.IsLike(no.ActionCode, no.Detail)))
                    continue;

                row = new AutomationSuggestion { OrgId = orgId, UserId = userId, Signature = signature, ActionCode = pattern.ActionCode, CreatedAt = now };
                db.AutomationSuggestions.Add(row);
                rows.Add(row);
            }
            else if (row.Status is AutomationSuggestionStatus.Dismissed or AutomationSuggestionStatus.Accepted)
            {
                continue;
            }

            row.PropertyId = pattern.PropertyId;
            row.Count = pattern.Count;
            row.WindowDays = pattern.WindowDays;
            row.Consistency = pattern.Consistency;
            row.DetailJson = AutomationSuggestionDetail.Of(pattern).ToJson();
            row.UpdatedAt = now;
            if (row.Status == AutomationSuggestionStatus.Proposed)
                open.Add(row);
        }

        return open;
    }

    // Each suggestion is told once: who ignores it finds it in its page, and is not interrupted again.
    private Guid? Choose(List<AutomationSuggestion> rows, List<AutomationSuggestion> candidates, DateTime now)
    {
        var today = RomeCalendar.StartOfDayUtc(RomeCalendar.DateInRome(now));
        if (rows.Count(row => row.NotifiedAt >= today) >= options.Value.NoticesPerDay)
            return null;

        var chosen = candidates.Where(row => row.NotifiedAt is null).OrderByDescending(row => row.Consistency).ThenByDescending(row => row.Count).ThenBy(row => row.Id).FirstOrDefault();
        if (chosen is null)
            return null;

        chosen.NotifiedAt = now;
        return chosen.Id;
    }

    private AutomationSuggestionKind KindOf(AutomationPattern pattern)
    {
        if (pattern.ActionCode == OperatorActionCodes.SupplierChoose)
            return AutomationSuggestionKind.Inline;
        return pattern.Consistency >= options.Value.PopupConsistency && (pattern.IsWeekly || pattern.Choice is not null) ? AutomationSuggestionKind.Popup : AutomationSuggestionKind.Toaster;
    }

    private static AutomationSuggestionStatus StatusOf(AutomationSuggestion row, DateTime now) =>
        row.Status == AutomationSuggestionStatus.Snoozed && row.SnoozedUntil <= now ? AutomationSuggestionStatus.Proposed : row.Status;

    private static void Move(AutomationSuggestion row, AutomationSuggestionStatus status, DateTime now)
    {
        row.Status = status;
        row.SnoozedUntil = null;
        row.UpdatedAt = now;
    }

    private static AutomationPattern PatternOf(AutomationSuggestion row)
    {
        var detail = AutomationSuggestionDetail.FromStored(row.DetailJson);
        return new AutomationPattern(
            row.ActionCode, detail.SubjectType ?? string.Empty, detail.Moment, detail.Situation, detail.Choice, detail.Weekday, row.PropertyId, row.Count, row.WindowDays, row.Consistency);
    }

    private async Task<List<AutomationSuggestionNames>> NamesAsync(Guid orgId, List<AutomationPattern> patterns, CancellationToken ct)
    {
        var suppliers = patterns.Select(pattern => IdOf(pattern.Choice, OperatorActionConditions.ChoiceSupplier)).OfType<Guid>().Select(id => (AgentMemorySubjectTypes.Supplier, id));
        var houses = patterns.Select(pattern => pattern.PropertyId).OfType<Guid>().Select(id => (AgentMemorySubjectTypes.Property, id));
        var labels = await subjects.LabelsAsync(orgId, [.. suppliers, .. houses], ct);
        var templateIds = patterns.Select(pattern => IdOf(pattern.Choice, OperatorActionConditions.ChoiceTemplate)).OfType<Guid>().Distinct().ToList();
        var templates = templateIds.Count == 0
            ? []
            : await db.MessageTemplates.AsNoTracking().Where(template => templateIds.Contains(template.Id)).ToDictionaryAsync(template => template.Id, template => template.Name, ct);
        return patterns.ConvertAll(pattern => new AutomationSuggestionNames(
            pattern.PropertyId is { } house ? labels.GetValueOrDefault((AgentMemorySubjectTypes.Property, house)) : null,
            IdOf(pattern.Choice, OperatorActionConditions.ChoiceSupplier) is { } supplier
                ? labels.GetValueOrDefault((AgentMemorySubjectTypes.Supplier, supplier))
                : IdOf(pattern.Choice, OperatorActionConditions.ChoiceTemplate) is { } template ? templates.GetValueOrDefault(template) : null));
    }

    private static Guid? IdOf(string? choice, string prefix) =>
        choice?.StartsWith(prefix, StringComparison.Ordinal) == true && Guid.TryParseExact(choice.AsSpan(prefix.Length), "N", out var id) ? id : null;

    private async Task<AutomationSuggestion> FindAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        if (!await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, null, ct))
            throw AgentErrors.NoAccess();
        return await db.AutomationSuggestions.FirstOrDefaultAsync(s => s.OrgId == orgId && s.UserId == userId && s.Id == id, ct) ?? throw AgentErrors.SuggestionNotFound();
    }

    private static DomainConflictException AlreadyDecided() => new("agent_suggestion_already_accepted", "AgentSuggestionAlreadyAccepted");

    private Task<IDbContextTransaction?> LockAsync(Guid orgId, string userId, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AutomationSuggestions, $"{orgId:N}:{userId}"));

    private async Task SaveAsync(IDbContextTransaction? transaction, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }
}
