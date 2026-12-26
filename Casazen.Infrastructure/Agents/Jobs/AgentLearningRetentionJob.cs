using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>Deletes what has been kept long enough. It runs with the engine off too: turning a function off never makes its data stay longer.</summary>
[DisableConcurrentExecution(timeoutInSeconds: 60)]
public sealed class AgentLearningRetentionJob(AppDbContext db, BuilderDraftCleaner drafts, BuilderSignals signals, IFeatureFlags featureFlags, TimeProvider clock, ILogger<AgentLearningRetentionJob> logger)
{
    public const string RecurringJobId = "agent-learning-retention";
    public const string Cron = "25 3 * * *";

    public async Task ExecuteAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var oldestAction = now.AddDays(-OperatorAction.RetentionDays);
        var actions = await db.OperatorActions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(a => a.OccurredAt < oldestAction).ExecuteDeleteAsync(ct);
        var suggestions = await db.AutomationSuggestions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(s => s.Status == AutomationSuggestionStatus.Proposed && s.UpdatedAt < oldestAction).ExecuteDeleteAsync(ct);
        await drafts.DiscardExpiredAsync(now, ct);
        var kept = await signals.KeepFromWhatExpiresAsync(now, ct);
        var requests = await DeleteRequestsAsync(now, ct);

        var asked = await AskAgainAsync(now, ct);
        var memories = await DeleteMemoriesAsync(now, ct);
        var lessons = await DeleteLessonsAsync(now, ct);
        var experiences = await DeleteExperiencesAsync(now, ct) + await DeleteSignalsAsync(now, ct);
        logger.LogInformation(
            "Agent learning retention: {Actions} actions, {Suggestions} suggestions, {Requests} requests, {Memories} memories, {Lessons} lessons and {Experiences} experiences deleted, {Kept} refused drafts learned, {Asked} memories to confirm again",
            actions, suggestions, requests, memories, lessons, experiences, kept, asked);
    }

    // Nobody can open them any more. The flow, the booking or the message they left stays in its own place, and so does the line of each write, without what it answered.
    private async Task<int> DeleteRequestsAsync(DateTime now, CancellationToken ct)
    {
        var expired = db.AgentRequests.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(r => r.ExpiresAt < now);
        var ids = (await expired.Select(r => r.Id).ToListAsync(ct)).ToHashSet();
        if (ids.Count == 0)
            return 0;

        var writes = db.AgentToolExecutions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var theirs = (await writes.Where(w => w.RunId == null && w.ResultJson != null).Select(w => new { w.Id, w.Key }).ToListAsync(ct))
            .Where(w => AgentRequestAction.RequestOf(w.Key) is { } request && ids.Contains(request))
            .Select(w => w.Id)
            .ToList();
        await writes.Where(w => theirs.Contains(w.Id)).ExecuteUpdateAsync(set => set.SetProperty(w => w.ResultJson, (string?)null), ct);
        return await expired.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
    }

    // With the flow go its lessons, the cases it was tried on and the versions nobody accepted.
    private async Task<int> DeleteLessonsAsync(DateTime now, CancellationToken ct)
    {
        var oldest = now.AddDays(-AgentLesson.RetentionDays);
        var flows = db.AgentFlows.IgnoreQueryFilters();
        await db.AgentTestCases.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(row => row.CreatedAt < oldest || (row.FlowId != null && !flows.Any(flow => flow.Id == row.FlowId && flow.OrgId == row.OrgId && flow.DeletedAt == null)))
            .ExecuteDeleteAsync(ct);
        await db.AgentCandidates.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(row => row.UpdatedAt < oldest || !flows.Any(flow => flow.Id == row.FlowId && flow.OrgId == row.OrgId && flow.DeletedAt == null))
            .ExecuteDeleteAsync(ct);
        return await db.AgentLessons.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(row => row.CreatedAt < oldest || (row.FlowId != null && !flows.Any(flow => flow.Id == row.FlowId && flow.OrgId == row.OrgId && flow.DeletedAt == null)))
            .ExecuteDeleteAsync(ct);
    }

    // Nobody wanted to keep the flow: how it was asked is not something to start from again.
    private async Task<int> DeleteExperiencesAsync(DateTime now, CancellationToken ct)
    {
        var oldest = now.AddDays(-AgentBuilderExperience.RetentionDays);
        var flows = db.AgentFlows.IgnoreQueryFilters();
        return await db.AgentBuilderExperiences.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(row => row.CreatedAt < oldest || !flows.Any(flow => flow.Id == row.FlowId && flow.OrgId == row.OrgId && flow.DeletedAt == null))
            .ExecuteDeleteAsync(ct);
    }

    private async Task<int> DeleteSignalsAsync(DateTime now, CancellationToken ct)
    {
        var oldest = now.AddDays(-AgentBuilderSignal.RetentionDays);
        var houses = db.Properties.IgnoreQueryFilters();
        var suppliers = db.TrustedSuppliers.IgnoreQueryFilters();
        return await db.AgentBuilderSignals.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(row => row.CreatedAt < oldest || (row.SubjectId != null
                && !houses.Any(house => house.Id == row.SubjectId && house.OrgId == row.OrgId && !house.IsDeleted)
                && !suppliers.Any(supplier => supplier.OrgId == row.OrgId && supplier.SupplierOrgId == row.SubjectId && supplier.RemovedAt == null)))
            .ExecuteDeleteAsync(ct);
    }

    // Agreements with people change: after six months the memory goes back to the person, who has a month to say it is still true.
    private async Task<int> AskAgainAsync(DateTime now, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentMemory))
            return 0;

        var until = now.AddDays(AgentMemoryRules.RecheckAnswerDays);
        var settings = db.AgentOrgSettings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        return await db.AgentMemories.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(m => m.Status == AgentMemoryStatus.Active && m.ExpiresAt <= now && (m.Scope == AgentMemoryScope.Person || m.Scope == AgentMemoryScope.Supplier))
            .Where(m => m.SourceReference == null || m.SourceReference != AgentMemoryRules.UntilReference)
            .Where(m => !settings.Any(s => s.OrgId == m.OrgId && !s.MemoryEnabled))
            .ExecuteUpdateAsync(
                set => set.SetProperty(m => m.Status, AgentMemoryStatus.Proposed)
                    .SetProperty(m => m.SourceReference, AgentMemoryRules.RecheckReference)
                    .SetProperty(m => m.ExpiresAt, until)
                    .SetProperty(m => m.UpdatedAt, now),
                ct);
    }

    private async Task<int> DeleteMemoriesAsync(DateTime now, CancellationToken ct)
    {
        var refusedBefore = now.AddDays(-AgentMemoryRules.RejectedDays);
        var rows = db.AgentMemories.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var deleted = await rows
            .Where(m => m.ExpiresAt <= now || (m.Status == AgentMemoryStatus.Rejected && m.UpdatedAt < refusedBefore))
            .ExecuteDeleteAsync(ct);

        // A house sold, a supplier left, a flow removed: nobody could find what was remembered about them.
        var houses = db.Properties.IgnoreQueryFilters();
        var suppliers = db.TrustedSuppliers.IgnoreQueryFilters();
        var members = db.OrgMembers.IgnoreQueryFilters();
        var flows = db.AgentFlows.IgnoreQueryFilters();
        var guests = db.Guests.IgnoreQueryFilters();
        return deleted + await rows
            .Where(m => (m.PropertyId != null && !houses.Any(p => p.Id == m.PropertyId && p.OrgId == m.OrgId))
                        || (m.SubjectType == AgentMemorySubjectTypes.Supplier && !suppliers.Any(s => s.OrgId == m.OrgId && s.SupplierOrgId == m.SubjectId && s.RemovedAt == null))
                        || (m.SubjectType == AgentMemorySubjectTypes.Member && !members.Any(member => member.Id == m.SubjectId && member.OrgId == m.OrgId))
                        || (m.SubjectType == AgentMemorySubjectTypes.Flow && !flows.Any(f => f.Id == m.SubjectId && f.OrgId == m.OrgId && f.DeletedAt == null))
                        || (m.SubjectType == AgentMemorySubjectTypes.Guest && !guests.Any(g => g.Id == m.SubjectId && g.OrgId == m.OrgId && !g.IsDeleted && g.DataAnonymizedDate == null)))
            .ExecuteDeleteAsync(ct);
    }
}
