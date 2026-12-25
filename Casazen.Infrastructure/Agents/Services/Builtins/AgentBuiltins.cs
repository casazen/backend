using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Regulatory;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Cleaning.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Regulatory.External;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Builtins;

/// <summary>
/// The jobs CasaZen does by itself, shown among the flows. State, numbers and switch are the ones of the services that do them: nothing is copied, so there is nothing to keep in
/// line. Only the two jobs that had no switch keep theirs in a row of the flows.
/// </summary>
public sealed class AgentBuiltins(
    AppDbContext db,
    IAgentAccess access,
    IHostAutomationService automations,
    UsualCleaningPlanner cleanings,
    AlloggiatiReceiptDownloads receiptDownloads,
    IFeatureFlags featureFlags,
    IAgentBuiltinTexts texts,
    TimeProvider clock)
{
    public const string StepKey = "builtin";
    public const string CredentialsRefused = "builtin.credentials_refused";

    private const string MessageMark = $"\"{nameof(RoutineActionType.MessageToGuest)}\"";
    private const string CleaningMark = $"\"{nameof(RoutineActionType.CreateCleaningRequest)}\"";

    public static Guid IdOf(Guid orgId, string key) => AgentIds.Of(orgId, $"builtin:{key}");

    public static string? KeyOf(Guid orgId, Guid flowId) => AgentBuiltinKeys.All.FirstOrDefault(key => IdOf(orgId, key) == flowId);

    /// <summary>They work on every house, so they are for who reaches all of them.</summary>
    public async Task<IReadOnlyList<AgentFlowView>> ListAsync(Guid orgId, string userId, AgentReach reach, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reach);

        if (reach.PropertyIds is not null)
            return [];

        var writes = await access.CanAsync(orgId, userId, "property.write", null, ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-AgentFlowService.StatsDays);
        List<AgentFlowView?> views =
        [
            await ReceiptsAsync(orgId, writes, since, ct),
            await UsualCleaningAsync(orgId, writes, since, ct),
            await ScheduledMessagesAsync(orgId, since, ct),
            .. await HostAutomationsAsync(orgId, userId, writes, since, ct),
        ];
        return views.OfType<AgentFlowView>().ToList();
    }

    public async Task<AgentFlowView?> FindAsync(Guid orgId, string userId, AgentReach reach, Guid flowId, CancellationToken ct)
    {
        if (KeyOf(orgId, flowId) is null || (await ListAsync(orgId, userId, reach, ct)).FirstOrDefault(view => view.Flow.Id == flowId) is not { } view)
            return null;

        return view with
        {
            Detail = new AgentFlowDetailView(
                [view.Version], [], new Dictionary<string, AgentWebhookTarget>(), new Dictionary<string, AgentRunStatus>(), new Dictionary<string, AgentToolEffect>(), null, null),
        };
    }

    public async Task SwitchAsync(Guid orgId, string userId, AgentReach reach, Guid flowId, bool on, CancellationToken ct)
    {
        if (await FindAsync(orgId, userId, reach, flowId, ct) is not { } view)
            throw AgentErrors.FlowNotFound();

        var key = view.Flow.BuiltinKey!;
        if (key == AgentBuiltinKeys.ScheduledMessages)
            throw new DomainConflictException("agent_builtin_not_switchable", "AgentBuiltinNotSwitchable");
        if (!view.CanEdit)
            throw AgentErrors.NotYours();

        if (KindOf(key) is { } kind)
            await SwitchAsync((await automations.ListAsync(orgId, ct)).First(known => known.Settings.Kind == kind).Settings, on, userId, ct);
        else
            await SwitchAsync(orgId, key, on, userId, ct);
    }

    public static DomainConflictException ReadOnly() => new("agent_builtin_read_only", "AgentBuiltinReadOnly");

    public static HostAutomationKind? KindOf(string key) => key switch
    {
        AgentBuiltinKeys.Balances => HostAutomationKind.Balances,
        AgentBuiltinKeys.GuestDocuments => HostAutomationKind.GuestDocuments,
        AgentBuiltinKeys.OwnerDocuments => HostAutomationKind.OwnerDocuments,
        AgentBuiltinKeys.BookingRequests => HostAutomationKind.BookingRequests,
        _ => null,
    };

    private Task<HostAutomationView> SwitchAsync(HostAutomation settings, bool on, string userId, CancellationToken ct) =>
        automations.SaveAsync(
            new HostAutomation
            {
                OrgId = settings.OrgId,
                Kind = settings.Kind,
                Enabled = on,
                Mode = settings.Mode,
                DaysBefore = settings.DaysBefore,
                Condition = settings.Condition,
                PropertyIds = settings.PropertyIds,
                OwnerIds = settings.OwnerIds,
            },
            userId,
            ct);

    private async Task SwitchAsync(Guid orgId, string key, bool on, string userId, CancellationToken ct)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentFlows, orgId.ToString("N")));
        var now = clock.GetUtcNow().UtcDateTime;
        var id = IdOf(orgId, key);
        var row = await db.AgentFlows.FirstOrDefaultAsync(flow => flow.OrgId == orgId && flow.Id == id, ct);
        if (row is null && !on)
        {
            row = new AgentFlow { Id = id, OrgId = orgId, Name = key, NormalizedName = AgentFlow.NormalizeName(key), BuiltinKey = key, CreatedByUserId = userId, CreatedAt = now };
            db.AgentFlows.Add(row);
        }

        if (row is not null)
        {
            row.Status = on ? AgentFlowStatus.Active : AgentFlowStatus.Paused;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    private async Task<AgentFlowView?> ReceiptsAsync(Guid orgId, bool writes, DateTime since, CancellationToken ct)
    {
        if (!receiptDownloads.Allowed || !featureFlags.IsEnabled(FeatureFlags.HostTaskAutomation))
            return null;

        var accounts = (await db.PropertyQuesturaCredentials.AsNoTracking().Where(c => c.OrgId == orgId).Select(c => new { c.AccountKey, c.UpdatedAt, c.LastVerificationOk }).ToListAsync(ct))
            .GroupBy(c => c.AccountKey).Select(account => account.MaxBy(c => c.UpdatedAt)!).ToList();
        if (accounts.Count == 0)
            return null;

        var stored = await db.AlloggiatiReceipts.AsNoTracking().CountAsync(r => r.OrgId == orgId && r.Mode == AlloggiatiMode.Live && r.CreatedAt >= since, ct);
        var off = await IsOffAsync(orgId, AgentBuiltinKeys.AlloggiatiReceipts, ct);
        var refused = accounts.Any(account => account.LastVerificationOk == false);
        return View(
            orgId, AgentBuiltinKeys.AlloggiatiReceipts, off ? AgentFlowStatus.Paused : refused ? AgentFlowStatus.NeedsAttention : AgentFlowStatus.Active, AgentAutonomy.WithinLimits,
            AgentTriggerKind.Schedule, writes, new AgentFlowStats(stored, stored, 0, 0), accounts.Max(account => account.UpdatedAt), refused && !off ? CredentialsRefused : null);
    }

    private async Task<AgentFlowView?> UsualCleaningAsync(Guid orgId, bool writes, DateTime since, CancellationToken ct)
    {
        if (!cleanings.Enabled
            || await db.PropertyCleaningSetups.AsNoTracking().Where(s => s.OrgId == orgId && s.Active).MaxAsync(s => (DateTime?)s.UpdatedAt, ct) is not { } changed)
            return null;

        // With a routine for the cleanings that one does the work, and has its own numbers.
        var byRoutine = await db.Routines.AsNoTracking().AnyAsync(r => r.OrgId == orgId && r.ActionsJson.Contains(CleaningMark), ct);
        var done = byRoutine ? 0 : await db.StayCleanings.AsNoTracking().CountAsync(c => c.OrgId == orgId && c.CreatedAt >= since, ct);
        var raised = nameof(ActivityType.CleaningDue);
        var left = byRoutine ? 0 : await db.InternalActivities.AsNoTracking().CountAsync(a => a.OrgId == orgId && a.ActivityType == raised && a.CreatedAt >= since, ct);
        return View(
            orgId, AgentBuiltinKeys.UsualCleaning, await IsOffAsync(orgId, AgentBuiltinKeys.UsualCleaning, ct) ? AgentFlowStatus.Paused : AgentFlowStatus.Active, AgentAutonomy.WithinLimits,
            AgentTriggerKind.Schedule, writes, new AgentFlowStats(done, done + left, left, 0), changed);
    }

    // The messages follow the routines that write them: they are turned on and off there.
    private async Task<AgentFlowView?> ScheduledMessagesAsync(Guid orgId, DateTime since, CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.Routines) || !featureFlags.IsEnabled(FeatureFlags.ScheduledMessages))
            return null;

        var writers = await db.Routines.AsNoTracking().Where(r => r.OrgId == orgId && r.ActionsJson.Contains(MessageMark)).Select(r => new { r.Active, r.TestMode }).ToListAsync(ct);
        if (writers.Count == 0)
            return null;

        var rows = await db.ScheduledMessages.AsNoTracking()
            .Where(m => m.OrgId == orgId && m.PlannedAtUtc >= since
                        && (m.Status == ScheduledMessageStatus.Sent || m.Status == ScheduledMessageStatus.Failed || m.Status == ScheduledMessageStatus.Blocked))
            .GroupBy(m => m.Status == ScheduledMessageStatus.Sent)
            .Select(group => new { Sent = group.Key, Count = group.Count() })
            .ToListAsync(ct);
        var sent = rows.Where(row => row.Sent).Sum(row => row.Count);
        return View(
            orgId, AgentBuiltinKeys.ScheduledMessages, writers.Any(routine => routine is { Active: true, TestMode: false }) ? AgentFlowStatus.Active : AgentFlowStatus.Paused, AgentAutonomy.WithinLimits,
            AgentTriggerKind.Event, canEdit: false, new AgentFlowStats(sent, rows.Sum(row => row.Count), 0, 0), null);
    }

    private async Task<IReadOnlyList<AgentFlowView>> HostAutomationsAsync(Guid orgId, string userId, bool writes, DateTime since, CancellationToken ct)
    {
        if (!writes || !featureFlags.IsEnabled(FeatureFlags.DashboardTodayCards))
            return [];

        var seesOwners = await access.CanAsync(orgId, userId, AgencyPermissions.OwnerManage, null, ct);
        var numbers = await db.HostAutomationRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && run.CreatedAt >= since)
            .GroupBy(run => new { run.Kind, run.Outcome })
            .Select(group => new { group.Key.Kind, group.Key.Outcome, Count = group.Count() })
            .ToListAsync(ct);
        var known = (await automations.ListAsync(orgId, ct)).ToDictionary(view => view.Settings.Kind);
        var views = new List<AgentFlowView>();
        foreach (var key in AgentBuiltinKeys.All)
        {
            if (KindOf(key) is not { } kind || known.GetValueOrDefault(kind) is not { Available: true, Settings: { } settings } || (kind == HostAutomationKind.OwnerDocuments && !seesOwners))
                continue;

            int Of(HostAutomationOutcome outcome) => numbers.Where(row => row.Kind == kind && row.Outcome == outcome).Sum(row => row.Count);
            var done = Of(HostAutomationOutcome.Sent) + Of(HostAutomationOutcome.Accepted) + Of(HostAutomationOutcome.Prepared);
            var status = !settings.Enabled ? AgentFlowStatus.Paused : settings.Mode == HostAutomationMode.Trial ? AgentFlowStatus.Testing : AgentFlowStatus.Active;
            var autonomy = settings.Mode switch
            {
                HostAutomationMode.Trial => AgentAutonomy.TestOnly,
                HostAutomationMode.Prepare => AgentAutonomy.Ask,
                _ => AgentAutonomy.WithinLimits,
            };
            views.Add(View(
                orgId, key, status, autonomy, kind == HostAutomationKind.BookingRequests ? AgentTriggerKind.Event : AgentTriggerKind.Schedule, canEdit: true,
                new AgentFlowStats(
                    done, done + Of(HostAutomationOutcome.LeftToHost) + Of(HostAutomationOutcome.Failed), Of(HostAutomationOutcome.Prepared) + Of(HostAutomationOutcome.LeftToHost), Of(HostAutomationOutcome.Running)),
                settings.UpdatedAt == default ? null : settings.UpdatedAt));
        }

        return views;
    }

    private Task<bool> IsOffAsync(Guid orgId, string key, CancellationToken ct) =>
        db.AgentFlows.AsNoTracking().AnyAsync(flow => flow.OrgId == orgId && flow.BuiltinKey == key && flow.DeletedAt == null && flow.Status == AgentFlowStatus.Paused, ct);

    private AgentFlowView View(
        Guid orgId, string key, AgentFlowStatus status, AgentAutonomy autonomy, AgentTriggerKind start, bool canEdit, AgentFlowStats stats, DateTime? changed, string? attention = null)
    {
        var name = texts.Name(key);
        var at = changed ?? clock.GetUtcNow().UtcDateTime;
        var definition = new AgentFlowDefinition
        {
            Goal = new AgentFlowGoal { Text = texts.Goal(key) },
            Triggers = [new AgentFlowTrigger { Kind = start }],
            Steps = [new AgentFlowStep { Key = StepKey, Kind = AgentStepKind.Builtin, Target = key }],
        };
        var id = IdOf(orgId, key);
        return new AgentFlowView(
            new AgentFlow
            {
                Id = id,
                OrgId = orgId,
                Name = name,
                NormalizedName = AgentFlow.NormalizeName(name),
                Status = status,
                AttentionCode = attention,
                Autonomy = autonomy,
                BuiltinKey = key,
                ActiveVersion = 1,
                LastVersion = 1,
                CreatedAt = at,
                UpdatedAt = at,
            },
            new AgentFlowVersion
            {
                Id = AgentIds.Of(id, "version"),
                OrgId = orgId,
                FlowId = id,
                Number = 1,
                Schema = definition.Schema,
                Goal = definition.Goal!.Text,
                DefinitionJson = definition.ToJson(),
                Author = AgentVersionAuthor.System,
                CreatedAt = at,
            },
            definition,
            canEdit,
            stats,
            new Dictionary<string, string?>());
    }
}
